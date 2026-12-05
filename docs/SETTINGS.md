# SPT-Redstone settings

All settings are in the F12 menu (BepInEx Configuration Manager) under **SPT-Redstone**. They are saved in `BepInEx/config/spt.redstone.cfg`.

- With **Show advanced** off, F12 shows four groups: "1. Upscaling (FSR 4)", "2. Ray tracing", "3. Frame generation and Anti-Lag" and "4. Overlay and notices".
- With **Show advanced** on, every setting is shown. The extra settings appear inside those four groups and in further groups.

The F12 name of a setting is often shorter than its key in the settings file. Each table gives both: the **F12 name** and the **cfg key**. The section heading above each table is the `[section]` of the settings file.

Column **Preset**: "yes" means the ray tracing Quality preset sets this value (see [Quality preset values](#quality-preset-values)). If you change such a value yourself, the preset shows Custom.

When a change does not apply at once, the table says so:

- **game start**: applies at the next game start.
- **next raid**: applies when the next raid loads.
- **hitch**: applies at once, with a short pause while something is rebuilt.

Versions 1.3 and 1.4 were not released on their own; their settings arrived with 1.5.0. When a description says "as in 1.3" or "as in 1.4", it means the look before that change.

Groups are listed in the order F12 shows them.

---

## 1. Upscaling (FSR 4)

### `[FSR: 1. FSR 4]`

| F12 name | cfg key | Default | Range / choices | What it does |
|---|---|---|---|---|
| FSR 4 upscaling | Enable | on | on / off | AMD FSR 4 in place of the game's FSR 3. Off = the game's own FSR 3.0 and its normal "FSR 3.0" row. |
| Quality mode in raid | Mode in raid | Quality | FollowGraphicsMenu, FullResolution, Quality, Balanced, Performance, UltraPerformance | FSR 4 mode in raids. FollowGraphicsMenu = the mode picked in Settings > Graphics. Used only while an AMD FSR 4 mode is picked there; any other value replaces that mode in raids (pick FollowGraphicsMenu to use Native AA or another mode from the Graphics menu in raids). The default applies to a new settings file only. Hitch. |
| Sharpness | Sharpness | 0.2 | 0 to 1 | AMD's sharpening after upscaling (0 = off). Default 0.2, and no sharpening at Native AA unless you set it (measured: less shimmer). No cost. Also the "AMD FSR 4 sharpness" row in Settings > Graphics. |
| *Advanced:* Upscaler | Upscaler | FSR 4 | FSR 4, FSR 3.1 | FSR 4 = AMD FSR 4 (FSR 3.1 takes over by itself if FSR 4 is not available or fails). FSR 3.1 = always FSR 3.1, for comparison. Applies at once, with one short pause. |
| *Advanced:* Native AA | Native AA | off | on / off | Render at (almost) full resolution and use FSR 4 only to smooth edges. Same as "Native AA" in the AMD FSR 4 row. |
| *Advanced:* Sharp textures (as with the game's FSR 3) | Match game texture sharpening for upscaling | on | on / off | Keeps textures as sharp as with the game's own FSR 3. Off = slightly blurrier textures. |
| *Advanced:* Quality mode in hideout and menus | Mode in hideout and menus | FollowGraphicsMenu | as "Mode in raid" | FSR 4 mode in the hideout and the menus. |

### `[FSR: 0. Module]`

| F12 name | cfg key | Default | Range / choices | What it does |
|---|---|---|---|---|
| Status | Status | (written by the mod) | read-only | "active", or why the FSR 4 part is not running. |
| *Advanced:* Load FSR 4 at game start | Load at game start | on | on / off | Off = the FSR 4 part is not loaded at all. For troubleshooting. Frame generation also needs it on. Game start. |

## 2. Ray tracing

### `[RT: 1. Ray tracing]`

| F12 name | cfg key | Default | Range / choices | Preset | What it does |
|---|---|---|---|---|---|
| Ray tracing | Enable | on | on / off | | Ray-traced lighting. Turning it on: game start. Turning it off: at once. Same as the "Ray tracing" row in Settings > Graphics. |
| Quality preset | Quality preset | Medium (12 and 16 GB cards); Low (8 GB) | Low, Medium, High, Max, Custom | | Detail and cost of ray tracing. Same as the "Lighting" row in Settings > Graphics. Custom = you changed a detail setting yourself. Some parts apply from the next raid. A new settings file starts at the card's preset: Medium with 12 or 16 GB of video memory (or when the card does not report it), Low with 8 GB (RX 9060 XT 8 GB, RX 9060). On a 12 GB or 8 GB card anything above that preset is allowed, with a warning that it can run out of video memory (at your own risk). A saved preset is never changed. |
| Ray tracing in the hideout | Ray tracing in the hideout | on | on / off | | Ray-traced bounce light, corner shading and lamp light in your hideout, never more than 20 % brighter than the game's own lighting there. Off = the game's own lighting in the hideout (raids are not affected). Applies at once. |
| On / off compare key | On / off key (A/B) | Left Ctrl + F6 | any key | | Switches ray tracing off and on while you play, to compare with the game's lighting. Every game start begins with it on. |
| *Advanced:* Bounce light and corner shading | Indirect light (GI + AO) | on | on / off | | Indirect light and ambient occlusion: the main part of ray tracing and most of its cost. Off = only ray-traced sun shadows remain. |
| *Advanced:* Ray-traced sun shadows | Sun shadows | on | on / off | | Ray-traced sun shadows on top of the game's own. Small cost. |
| *Advanced:* Video memory guard | VRAM guard | 0 | 0, 1 | | When video memory looks too full at raid start: 0 = warn and use ray tracing anyway, 1 = no ray tracing in that raid. Next raid. |
| *Advanced:* Paused | Paused | off | on / off | | On = ray tracing is paused and the game's lighting is shown. It stays loaded, so switching back is instant. Same as Lighting "Off" in Settings > Graphics. |
| *Advanced:* Rebuild hideout scene (ray tracing) | Rebuild hideout scene | off | on / off | | Reads the hideout again for ray tracing, for example after a mod placed new objects there. Switches itself off again. The game's own lighting shows for a second or two. |
| Ray tracing in scopes | Ray tracing in scopes | Full | Off, SunShadows, Full | yes | Ray-traced lighting inside magnified scopes. Off = the game's own lighting in the scope; SunShadows = ray-traced sun shadows only (small cost); Full = also bounce light and corner shading, so the picture in the lens matches the one around it (about 1 ms while aiming). No cost while not aiming. Off frees its video memory at the next raid. |
| *Advanced:* Pause GI and reflections under thermal | Pause GI and reflections under thermal | on | on / off | | Ray tracing pauses while thermal vision is on: the thermal picture replaces the lighting. Off = keep ray tracing running under thermal vision. |
| *Advanced:* Shadow proxies cast shadows only | Shadow proxies cast shadows only | on | on / off | | The game's shadow-only stand-in models block sunlight and lamp light as in the game, but do not reflect or bounce light (no doubled walls in the bounce light). Next raid. Leave on. |
| *Advanced:* Replace game SSAO | Replace game SSAO | on | on / off | | Turns the game's own SSAO off while ray-traced corner shading is on. The game's SSAO is screen-based: its dark areas under vehicles and in corners grow and shrink as you move. Your SSAO setting comes back when ray tracing is off. Leave on. |
| *Advanced:* Remove leftover game sky ambient | Remove leftover game sky ambient | on | on / off | | On maps where the game adds an extra sky glow on top of its own lighting, leave it out while ray-traced bounce light is drawn (ray tracing already brings the sky light). |

### `[RT: 2. Quality]` (shown in this group)

| F12 name | cfg key | Default | Range / choices | Preset | What it does |
|---|---|---|---|---|---|
| Light bounces | Bounces | 2 | 1 to 4 | yes | How many times light bounces. 2 or more = rooms, covered areas and canyons also get light bounced in from sunlit ground and lamp-lit rooms. Each extra bounce costs about as much as the first. |

### `[RT: 9. Reflections]` (shown in this group)

| F12 name | cfg key | Default | Range / choices | Preset | What it does |
|---|---|---|---|---|---|
| Ray-traced reflections | Ray-traced reflections | on | on / off | | Real reflections on smooth surfaces in place of the game's sky-only reflections. Rough surfaces keep the game's look. Hitch. |

### `[RT: 6. Lamps]` (shown in this group)

| F12 name | cfg key | Default | Range / choices | Preset | What it does |
|---|---|---|---|---|---|
| Ray-traced flashlight shadows | Ray-traced flashlight shadows | on | on / off | | Your flashlight and weapon light cast real shadows of everything in the beam (props, door frames, walls). So do muzzle flashes, grenades, flashbangs, flares, other players' lights and nearby lamps that have a game shadow, as far as "Shadowed lights per frame" and the screen budget allow. Lit surfaces keep the game's brightness. Small cost. |
| Shadows from all lamps | Shadows from all lamps | off | on / off | yes | Every lamp, fire and light in view casts ray-traced shadows, also the many the game draws without any shadow. On at the High and Max presets. About 0.5 to 1.5 ms. |
| Ceiling panel shadows (Labs) | Area-light shadows | on | on / off | | The ceiling light panels of The Lab cast soft ray-traced shadows (under desks, behind pillars and containers) and no longer shine through walls. Only in The Lab. Off on the Low preset (it sets 0 panels). |
| Ray-traced light shafts | Light shafts | on | on / off | | The glowing dust halos and light cones of the brightest lamps near you are cut by walls, shelves and floors instead of shining through them. Unblocked, they look as the game draws them. Flashlight beams stay the game's. Small cost. |
| Glowing surfaces light the room | Glowing surfaces light the room | on | on / off | yes | Screens, exit signs, chemlights and other glowing surfaces without a lamp of their own softly light the walls, floors and desks in front of them, with real shadows. Small cost, only near such surfaces. |
| Glow light strength | Glow light strength | 0.5 | 0 to 1 | | How bright the light from glowing surfaces is: 0 = none, 1 = the full physical amount. 0.5 keeps it subtle. |
| Glowing surfaces in reflections | Glowing surfaces in reflections | on | on / off | yes | Lamps, screens and signs glow in ray-traced reflections (puddles, polished floors) as in the game's own reflections, instead of showing dark. Almost no cost. |

### `[RT: 3. Sun]` (shown in this group)

| F12 name | cfg key | Default | Range / choices | Preset | What it does |
|---|---|---|---|---|---|
| Sun shafts | Sun shafts | Medium | Off, Medium, High | yes | Soft beams of sunlight through windows, doorways and trees, cut by walls and leaves. Off by night and when fully overcast. Medium costs about 0.15 ms in daylight; High is sharper and costs about 0.1 ms more. |

### `[RT: 10. Camera and light]` (shown in this group)

The other settings of this section are under [Ray tracing: brightness and look](#ray-tracing-brightness-and-look).

| F12 name | cfg key | Default | Range / choices | Preset | What it does |
|---|---|---|---|---|---|
| Weather look | Weather | FollowWeather | FollowWeather, Game | | FollowWeather: foggy weather looks foggy on every map (never thicker than about 150 m of visibility), rain and snow haze the air a little, and on partly cloudy days the sun is at full strength between the clouds. Game = the game's own look. Only your picture changes: in Fika, players without SPT-Redstone see the game's thinner fog. No cost. |
| Camera stage | Camera stage | on | on / off | | SPT-Redstone's own camera in place of the game's exposure, glow and colour filter. The exposure adapts both ways (never brighter at night), bright lights get a soft lens glow instead of a haze over everything bright, lamps and sunsets keep their colour, and there is no colour banding. Night vision, thermal vision, menus and the hideout keep the game's camera. Costs slightly less than the game's own. |
| Camera colour | Camera colour | Neutral | Neutral, Game | | Neutral = colours as a photo camera records them, with a gentle white balance. Game = the game's own colour filter (its yellow-green tint) on top of the camera stage. |
| Lighting look | Lighting look | Realistic | Game, Balanced, Realistic | | How much ray-traced shade and bounce colour shows. Game = the look of earlier versions. Realistic = real shade under roofs, vehicles and in alleys, colour bleeding from brick and grass, and light that adds up like real light. Balanced = in between. Players and bots keep the game's look, and dark places never get darker than the game's own lighting. No cost. The preset never changes it. |
| Sun and surface detail | Sun and surface detail | Half | Off, Half, Full | yes | The sun shades round shapes and the ground like a real sun, surfaces get their faint natural sheen, leaves glow when you look toward a low sun, and rough metal takes the colour of its surroundings. Shadows are never made darker, and players keep their look. Off = the game's sun, Full = the full effect. About 0.1 to 0.2 ms. |

### `[RT: 0. Module]`

| F12 name | cfg key | Default | Range / choices | What it does |
|---|---|---|---|---|
| Status | Status | (written by the mod) | read-only | "active", or why ray tracing is not running. |
| *Advanced:* Load ray tracing at game start | Load at game start | on | on / off | Off = the ray-tracing part is not loaded at all. For troubleshooting. Game start. |

## 3. Frame generation and Anti-Lag

### `[FSR: 4. Frame Generation]`

| F12 name | cfg key | Default | Range / choices | What it does |
|---|---|---|---|---|
| Frame generation | Enable frame generation | on | on / off | AMD FSR frame generation: about twice the frames on screen, for smoother motion. Adds a little input delay; best when you already have 60 fps or more. Needs FSR 4 upscaling and an AMD FSR 4 mode. Turning it on the first time: game start. After that it switches on and off at once. |
| Frame generation off in scopes | Off while aiming through an optic | off | on / off | No generated frames while you aim through a magnified scope, where they can smear. |
| Frame generation status | Status | (written by the mod) | read-only | What frame generation is doing, for example waiting for a game restart. |
| *Advanced:* HUD handling | HUD handling | None | None, HudlessCopy | None = normal. HudlessCopy = try this if HUD text or markers wobble or smear while you turn. |
| *Advanced:* Off in inventory and menus | Off in inventory and menus | on | on / off | No generated frames in the inventory, traders, map, settings and menus. |
| *Advanced:* Async compute | Async compute | on | on / off | Runs frame generation alongside the game's own work on the graphics card: slightly less input delay. Hitch. |
| *Advanced:* Debug: tear lines | Debug: tear lines | off | on / off | Troubleshooting: coloured bars at the screen edges of generated frames. |

### `[FSR: 5. Anti-Lag 2]`

| F12 name | cfg key | Default | Range / choices | What it does |
|---|---|---|---|---|
| Anti-Lag 2 | AMD Anti-Lag 2 | on | on / off | AMD Anti-Lag 2: lowers input delay. Helps most when the graphics card is the limit. Works with or without frame generation, and replaces the driver's own Anti-Lag while on. Applies at once. |
| *Advanced:* Anti-Lag 2 status | Status | (written by the mod) | read-only | What Anti-Lag 2 is doing. |

## 4. Overlay and notices

### `[FSR: 2. Display]`

| F12 name | cfg key | Default | Range / choices | What it does |
|---|---|---|---|---|
| Show overlay | Show overlay | off | on / off | A small panel: frame rate and frame times, FSR 4 state and resolution, ray-tracing state, preset and GPU cost, video memory. |
| Overlay key | Overlay key | Left Ctrl + F4 | any key | Shows or hides the overlay. |
| Show FSR status line | Show status line | on | on / off | A short line at the top of the screen for a few seconds when a raid or the hideout starts and when FSR 4 changes, for example "FSR 4.1.1 active - 1440p -> 2160p - Quality". |
| *Advanced:* FSR 4 / FSR 3 compare key | Compare key | Left Ctrl + F5 | any key | Switches between FSR 4 and the game's FSR 3 while you play. Every game start begins with FSR 4. |
| *Advanced:* Overlay corner | Overlay corner | TopLeft | TopLeft, TopRight, BottomLeft, BottomRight | Screen corner of the overlay. |
| *Advanced:* Status line seconds | Status line seconds | 6 | 2 to 20 | How long the FSR status line stays on screen. |
| *Advanced:* Show AMD FSR 4 in the Graphics menu | Graphics menu integration | on | on / off | Shows "AMD FSR 4" (with Native AA) in place of the game's "FSR 3.0" row. Applies the next time you open Settings. |
| *Advanced:* Sharpness row in the Graphics menu | Sharpness row in Graphics menu | on | on / off | Adds the "AMD FSR 4 sharpness" row under the AMD FSR 4 row. |

### `[SPT-Redstone: 0. General]`

| F12 name | cfg key | Default | Range / choices | What it does |
|---|---|---|---|---|
| Show notices | Show notices | on | on / off | Short messages on screen (about 4 s) when something needs your attention, for example why ray tracing could not start. Each at most once per game session. They are also written to the BepInEx log. |
| *Advanced:* Notice position | Notice position | TopCentre | TopCentre, TopLeft, TopRight, BottomLeft, BottomRight | Where notices appear. |

---

## Internal (written by the mod)

Advanced only. These values are written by the mod. Do not change them.

| F12 name | Section / cfg key | What it holds |
|---|---|---|
| FSR 4 start guard | `[FSR: Internal]` FSR 4 start guard | Set while FSR 4 starts. If the game closes unexpectedly then, the next start uses the game's own upscaling once and says so. |
| Settings version | `[FSR: Internal]` ConfigVersion | Settings file version. |
| Last picture size | `[RT: 5. Debug]` Last render size (automatic) | The render size of the last raid, so ray tracing can prepare before the next one. |
| AO with game SSAO moved to 0.5 | `[RT: 5. Debug]` AO with game SSAO: default 0.5 applied (automatic) | Set once the corner shading strength used with the game's SSAO was moved from the old default 1.0 to the new default 0.5. |
| 1.4 settings switched on | `[RT: 5. Debug]` 1.4 settings: new defaults applied (automatic) | Set once the ray-tracing settings added in 1.4 got their default (on) in an existing settings file. |
| 1.4 settings: new defaults applied (automatic) | `[FSR: Internal]` 1.4 settings: new defaults applied (automatic) | The same for the FSR settings added in 1.4. |

## Ray tracing: brightness and look

Advanced only. Most of these cost nothing; the table says when one does.

### `[RT: 1. Ray tracing]`

| F12 name | cfg key | Default | Range | What it does |
|---|---|---|---|---|
| Bounce light brightness (GI strength) | GI strength | 1.0 | 0 to 4 | Brightness of the bounce light. 1 = matched to the game's lighting. |
| Corner shading strength (AO strength) | AO strength | 1.0 | 0 to 1 | How dark corners and contact areas get, while the game's SSAO is off. 0 = no ray-traced corner shading. |
| Corner shading with the game's SSAO | AO strength with game SSAO | 0.5 | 0 to 1 | The same, while the game's own SSAO is on. Both darken corners, so you may want less here. 0 = leave corners to the game's SSAO. |
| Unused (GI before HBAO) | GI before HBAO | on | on / off | No longer used. Kept so older settings files still load. |
| Match the game's brightness | Game match | 1 | 0 to 1 | Keeps ray-traced light close to the game's own brightness (corner shading is kept). 0 = ray tracing's own brightness. |
| Match: darkest | Game match: darkest | 0.92 | 0.1 to 1 | How much darker than the game's lighting ray tracing may be. |
| Match: brightest | Game match: brightest | 1.20 | 1 to 4 | How much brighter than the game's lighting ray tracing may be (1.20 = 20 % brighter). |
| Match: colour | Game match: tint | 0.5 | 0 to 1 | Colour of the bounce light: 0 = ray tracing's own colours, 1 = the game's ambient colour. |
| Match: indoor blend | Game match: indoor blend | on | on / off | Fine-tuning of the brightness match indoors. Leave on. |
| Game diffuse factor at ray hits | Game diffuse factor at hits | 1 | 0 to 1 | How much of the game's own darkening of surface colour the light bouncing off surfaces takes over. 1 = the game's full factor, 0 = none, as in 1.3 (slightly brighter bounce light). Next map load. |

### `[RT: 2. Quality]`

| F12 name | cfg key | Default | Range | What it does |
|---|---|---|---|---|
| Underground maps: no sky light at hits | Underground maps: no sky light at hits | on | on / off | No sky light underground (The Lab). Leave on. |

### `[RT: 10. Camera and light]`

The five main settings of this section are shown in group "2. Ray tracing" (see above). The F12 name is the same as the cfg key.

Lighting look:

| cfg key | Default | Range | What it does |
|---|---|---|---|
| Lighting look: keep dark places readable | on | on / off | Balanced and Realistic: where the game's own picture is dark (rooms, night, deep shade), ray tracing never takes away the game's own fill light. Corner shading stays. Off = the look's full range everywhere (can be much darker). Leave on. |
| Lighting look: darkest override | -1 | -1 to 1 | Tuning: how much darker than the game the surroundings may get (Balanced 0.75, Realistic 0.10). -1 = the look's own value. |
| Lighting look: brightest override | -1 | -1 to 4 | Tuning: how much brighter than the game they may get (Balanced 1.40, Realistic 1.70). -1 = the look's own value. |
| Lighting look: tint override | -1 | -1 to 1 | Tuning: how much the bounce light is pulled toward the game's ambient colour (Balanced 0.30, Realistic 0.10). -1 = the look's own value. |
| Lighting look: linear light sum override | -1 | -1 to 1 | Tuning: how far bounce light adds to the game's light like real light (1) instead of in the game's own colour space (0) (Balanced 0.5, Realistic 1). -1 = the look's own value. |
| Lighting look: in fog, ease toward the Game look | 1 | 0 to 1 | In fog, light comes from all around, so shade is not as deep. 1 = the look moves toward Game as the fog thickens (clear weather is not affected); 0 = the look's full shade in fog too (can be much darker than the game). Leave at 1. |
| Lighting look: when overcast, ease toward the Game look | 1 | 0 to 1 | Balanced / Realistic: on an overcast day (no direct sun, also in rain) all light comes from the sky, so shade is not as deep. 1 = the look moves toward Game as the clouds close (clear and partly cloudy days and nights are not affected); 0 = the look's full shade when overcast too (can be much darker than the game). Leave at 1. |

Sun and surface detail (the parts of "Sun and surface detail"):

| cfg key | Default | Range | What it does |
|---|---|---|---|
| Sun detail: real sun shading | on | on / off | Sunlight rolls off softly on round forms instead of the game's hard edge. Sunlit trees and grass look as in the game. (Off by default in 1.5.1 only, while it made sunlit leaves and ground darker; fixed in 1.5.2.) Off = the game's sun shading. |
| Sun detail: surface sheen | on | on / off | Every non-metal reflects at least a little (2 %), so dark walls and props get the faint sheen real surfaces have instead of looking ink-black. Not on players. |
| Sun detail: leaves glow against the sun | on | on / off | Leaves and grass between you and a low sun glow green-yellow, as sunlight shines through thin leaves. Not on players. Costs a little in forests. |
| Sun detail: leaf glow strength | 0.6 | 0 to 1 | How much sunlight passes through leaves at Full (Half uses half of it). 0.6 = like thin real leaves. |
| Sun detail: rough reflections from surroundings | on | on / off | Rough metal, semi-gloss paint and wet rough ground reflect the colour and brightness of their surroundings instead of the grey sky. |
| Sun detail: remove the game rim brightening | off | on / off | Tuning: the game brightens every prop toward its edges whatever the light. On = the sun shading takes an average of that out. Off = keep the game's look. |

Surfaces and bounce colour:

| cfg key | Default | Range | Preset | What it does |
|---|---|---|---|---|
| Specular anti-aliasing | on | on / off | yes | Bumpy shiny surfaces (wet asphalt, corrugated metal, gravel, bolts) stop sparkling and shimmering. Where the detail is finer than a pixel, the gloss is softened to what that detail would look like from this distance, keeping its average brightness. About 0.1 ms. Off = the game's look. Off at the Low preset. |
| Specular anti-aliasing strength | 1 | 0.25 to 2 | | How much that gloss is softened. 1 = the physically based amount; lower keeps more sparkle, higher calms it more. |
| Reflection horizon fade | on | on / off | | Shiny bumps seen at a flat angle no longer glint where they would reflect the inside of the surface itself. Off = the game's look. |
| Bounce albedo from linear texture means | on | on / off | | Bounce light takes the true average colour of each texture. Off = the older way, about 10 % darker on typical textures. Next map load. No cost in the raid. |
| Bounce albedo calibration | 1 | 1 to 1.6 | | Bounce light uses the surface colour times this factor (at most 0.9), for ray hits only; what you see of the surfaces does not change. 1 = off. Next map load. |
| GI sky without the fake ground bounce | off | on / off | | The game adds a fake "light bouncing up from the ground" to its sky light; ray-traced bounce light already brings the real one. On = rays that leave the scene downward (map edges, slopes) no longer get the fake part. It also changes the brightness match and the far distance, so it is off by default. No cost. |

Camera and exposure:

| cfg key | Default | Range | What it does |
|---|---|---|---|
| Exposure fixes (meter size, same speed at any frame rate) | on | on / off | The game's own eye adaptation runs at its 60 fps speed at any frame rate (without the fix it is twice as fast at 120 fps), and its light meter reads a correctly sized image. No visible change at 60 fps. |
| Exposure: dark-scene boost (stops) | 0 | 0 to 2.2 | The game's own eye adaptation can only darken the picture. Above 0, dark scenes by day may be brightened up to this many photographic stops (1 = twice as bright). Never at night, with night vision or with thermal vision. 0 = the game's exposure. |
| Camera: lens glow | 0.02 | 0 to 0.1 | How much light the lens spreads around bright sources (the sun, lamps, fire). It only moves light; it adds none. 0 = off. |
| Camera: dark-scene boost, interiors (stops) | 0.5 | 0 to 1 | By day, dark interiors may be brightened up to this many stops over the game's limit (1 = twice as bright). Outdoors 60 % of it with Neutral colour, all of it with Game colour. Never at night. 0 = the game's limit. |
| Camera: interior darkening (share of the game step) | 0.5 | 0 to 1 | The game exposes interiors darker than outdoors on purpose. 1 = the game's full step, 0.5 = half of it, 0 = none. |
| Camera: adaptation to brighter light (s) | 0.4 | 0.05 to 5 | How fast the picture darkens when you step into bright light, in seconds. The same at any frame rate. |
| Camera: adaptation to darker scenes (s) | 1.2 | 0.05 to 5 | How fast the picture brightens when you step into a darker place, in seconds. The same at any frame rate. |
| Camera: white balance | 0.6 | 0 to 1 | Neutral colour only: how much the camera corrects the colour of daylight (1 = fully neutral, 0 = none). Sunsets stay warm below 1; interiors and nights are not corrected. |
| Camera: vignette | 0.4 | 0 to 2 | Natural corner darkening of a lens, following the field of view (weaker when aiming). 0 = off. |
| Camera: dither | on | on / off | Invisible fine noise that stops colour bands in night skies, fog and dark gradients. |
| Camera: verify D3D11 state (debug) | off | on / off | Troubleshooting: checks after every frame that the camera stage left the game's graphics state as it was (about 30 microseconds). On a difference it turns the camera stage off for the session and writes why to the log. |

One more camera row at the end of this section holds the exposure where it is, for side-by-side comparisons. Leave it off for play.

## Ray tracing: characters and doors

Advanced only. Section `[RT: 8. Characters and doors]`.

| F12 name | cfg key | Default | Range | Preset | What it does |
|---|---|---|---|---|---|
| Characters | Characters | 1 | 0, 1, 2 | yes | Players, bots and bodies block bounce light and get contact shading. 0 = off, 1 = the nearest 8, 2 = the nearest 32. The nearest of them get their real shape (below), the others simple shapes. |
| Character range (m) | Character range (m) | 30 | 10 to 100 | yes | Characters further away are left out. |
| Real shapes of players, bots and bodies | Real shapes: other characters | on | on / off | yes | The nearest players, bots and bodies block light with their real body, gear and weapon instead of simple shapes. Off on the Low preset. Small cost. |
| Real shapes: nearest players and bots | Real shapes: how many | 4 | 0 to 12 | yes | How many of the nearest characters get their real shape. |
| Real shapes: range (m) | Real shapes: range (m) | 15 | 5 to 60 | yes | Characters further away keep simple shapes. |
| Real shape of your weapon and arms | Real shapes: own weapon and arms | on | on / off | yes | Your own weapon and arms block bounce light and lamp light. They never shadow your own flashlight, as in the game. |
| Real shape of your body | Real shapes: own body | on | on / off | yes | Your own body (torso, legs, vest, backpack) blocks bounce light and lamp light, for example contact shading at your feet. |
| Characters in sun shadows | Characters in sun shadows | off | on / off | | Characters also cast ray-traced sun shadows (only with Sun apply mode 2). Leave off. |
| Moving doors | Moving doors | on | on / off | yes | Opening and closing doors update the ray-traced light. |
| Full scene refresh every N frames | TLAS rebuild every N frames | 120 | 0 to 600 | | How often the moving parts of the ray-traced scene are fully refreshed (0 = never). Leave as is. |
| First-person motion fix | First-person motion fix | off | on / off | | Experimental fix for smearing on your arms and weapon. Leave off. |
| Debug: show character shapes | Debug: show proxies | off | on / off | | Troubleshooting: draws the character shapes as lines. |

## Ray tracing: denoiser

Advanced only. Section `[RT: 4. Denoiser]`. The denoiser is AMD FSR Ray Regeneration. For the six tuning values, a negative number means AMD's default, which is recommended.

| F12 name | cfg key | Default | Range / choices | What it does |
|---|---|---|---|---|
| Denoiser off (raw picture) | No denoiser | off | on / off | Shows the raw, grainy ray-traced light. Troubleshooting only. |
| Slow-state self-check | Slow-state self-check | on | on / off | Rebuilds the denoiser by itself when it suddenly turns very slow because video memory ran full (a short pause each time). Leave on. |
| Disocclusion threshold | Disocclusion threshold | -1 | number | When newly revealed areas start over. |
| Stability bias | Stability bias | -1 | number | Higher = steadier light, but slower to react to changes. |
| Normal strength | Normal strength | -1 | number | How much surface direction keeps edges apart. |
| Kernel relaxation | Kernel relaxation | -1 | number | How widely it blurs. |
| Denoiser max radiance | Denoiser max radiance | -1 | number | The brightest light it accepts. |
| Radiance clip std K | Radiance clip std K | -1 | number | How hard it cuts off outliers. |
| Denoiser resolution | Denoiser resolution | FollowPreset | FollowPreset, Full, P75, P67, P50 | Resolution at which ray-traced light and reflections are denoised. Full = sharpest; P75 / P67 / P50 = 75 / 67 / 50 % per side, cheaper (P50 softens mirror reflections). FollowPreset = 75 % on Low and Medium, full on High and Max. Sun shadows always stay at full resolution. Hitch. |

## Ray tracing: foliage and glass

Advanced only. Section `[RT: 7. Foliage]`.

| F12 name | cfg key | Default | Range | Preset | What it does |
|---|---|---|---|---|---|
| Foliage in rays | Foliage in rays | 1 | 0, 1, 2 | yes | Whether leaves block light: 0 = no (cheapest), 1 = for bounce light and corner shading, 2 = also for bounced sun and lamp light. Forests cost more with leaves. |
| Leaves in sun shadows | Leaves in sun shadows | off | on / off | | Leaves also cast ray-traced sun shadows. Not needed: the game already draws moving leaf shadows. |
| Unused (terrain trees) | Terrain trees | on | on / off | | No longer used. Kept so older settings files still load. |
| Leaf opacity scale | Leaf opacity scale | 1 | 0 to 2 | | How much light leaves block (1 = as dense as they look). |
| Foliage LOD | Foliage LOD | 1 | 0, 1 | yes | Detail of trees and bushes in the rays: 0 = full detail, 1 = simpler models (cheaper in forests, looks the same). Next raid. |
| Leaf distance (m) | Leaf distance (m) | 0 | 0 to 500 | | Leaves further away are ignored (0 = no limit). |
| Bounce light leaf range (m) | GI leaf range (m) | 20 | 0 to 500 | yes | Bounce light is blocked only by leaves within this distance (0 = any distance). |
| Leaf ray test | Leaf ray test | 0 | 0 to 65535 | | For testing only. Leave at 0. |
| Leaf opacity source | Leaf opacity source | 0 | 0 to 2 | | For testing only. Leave at 0. |
| Glass in rays | Glass in rays | 1 | 0, 1 | | Windows, glass doors and car glass: 1 = light through glass is dimmed a little and reflections show the glass; 0 = ray tracing ignores glass. Needs "Foliage in rays" 1 or 2, so on the Low preset glass is ignored. |
| Glass transmission | Glass transmission | 0.85 | 0.5 to 1 | | How much light a clear window lets through (real glass: about 0.8 to 0.9). |
| Glass opacity from the material | Glass opacity from the material | on | on / off | | Dirty or tinted windows block as much light in ray tracing as the game draws them blocking. Next map load. |

## Ray tracing: lamps and light sources

Advanced only. Section `[RT: 6. Lamps]`. The first four settings of this section are shown in group "2. Ray tracing" (see above). The lamps' own direct light stays the game's. These settings control the bounce light they add, their ray-traced shadows, the Labs ceiling panels and the light shafts.

| F12 name | cfg key | Default | Range | Preset | What it does |
|---|---|---|---|---|---|
| Lamp bounce | Lamp bounce | on | on / off | yes | The map's lamps light up their surroundings with bounce light. |
| Lamps per frame | Lamps per frame | 32 | 16 to 128 | yes | How many of the nearest, strongest lamps add bounce light at a time. More = better-lit interiors, a little more cost. |
| Lamp samples per hit | Lamp samples per hit | 1 | 1, 2 | yes | Shadow rays per lamp test. 2 = slightly less grain, more cost. |
| Lamp range (m) | Lamp range (m) | 60 | 20 to 120 | yes | Lamps further away add no bounce light. |
| Lamp strength | Lamp strength | 1 | 0 to 4 | | Brightness of the lamps' bounce light (1 = matched to the game). |
| Area light scale | Area light scale | 1 | 0 to 10 | | Bounce light from panel-shaped lamps. Leave as is. |
| Tube light scale | Tube light scale | 1 | 0 to 10 | | Bounce light from tube lamps. Leave as is. |
| Custom light scale | Custom light scale | 1 | 0 to 10 | | Bounce light from the game's special lamps. Leave as is. |
| Lamp brightness limit | Lamp max radiance | 8 | 1 to 100 | | Limits very bright lamp light to stop flickering bright dots. Leave as is. |
| Indoor factor | Indoor factor | 1 | 0 to 1 | | How much sky light is dimmed indoors (0 = not at all, 1 = as the game does). Lower = brighter interiors. |
| Emissive light scale | Emissive light scale | 1 | 0 to 10 | | Bounce light from glowing signs, screens and bulbs that have no lamp of their own (0 = off). |
| Debug: lamps only | Debug: lamps only | off | on / off | | Troubleshooting: bounce light shows only lamp light. |
| Dynamic lights | Dynamic lights | on | on / off | | Lights that appear during the raid (muzzle flashes, explosions, flares, fires, flashlights) add bounce light too. |
| Dynamic lights per frame | Dynamic lights per frame | -1 | -1 to 64 | | How many of those lights are used at a time, on top of the lamps. -1 = half of "Lamps per frame". |
| Dynamic light denoiser hint | Dynamic light denoiser hint | 1 | 0, 1, 2 | | Makes short flashes show at once and leave no trail: 0 = off, 1 = short flashes, 2 = every light switching on or off. |
| Dynamic light hint radius | Dynamic light hint radius | 1.5 | 0.5 to 4 | | How large an area around a flash is refreshed. Leave as is. |
| Muzzle flash hold (s) | Muzzle flash hold (s) | 0.08 | 0 to 0.3 | | How long a muzzle flash's light lingers, so automatic fire gives a steady glow instead of flicker. |
| Explosions in bounce | Explosions in bounce | on | on / off | | Grenades, mines, flashbangs, artillery and bursting lamps light up their surroundings for a moment. Needs "Dynamic lights". |
| Muzzle flashes in bounce | Muzzle flashes in bounce | on | on / off | | Muzzle flashes (yours, other players' and bots') light up their surroundings. Needs "Dynamic lights". |
| Flashlights in bounce | Flashlights in bounce | on | on / off | | Flashlights, weapon lights and helmet lights light up their surroundings. Infrared lights and lasers are left out. |
| Flares in bounce | Flares in bounce | on | on / off | | Signal flares light up their surroundings in their colour while they fly. |
| Fires, candles and gas lamps | Fires, candles and gas lamps | on | on / off | | Fires, candles, gas lamps and garlands that the raid-start lamp list missed (lit later, or appearing during the raid) light up their surroundings too. |
| Vehicle and plane lights | Vehicle and plane lights | on | on / off | | The lights of the BTR and the airdrop plane add bounce light. |
| Rocket explosions | Rocket explosions | on | on / off | | Rocket launcher hits light up their surroundings for a moment (the game gives them no light). |
| Distant shooter flashes | Distant shooter flashes | on | on / off | | Shooters more than 20 m away and out of view still light their surroundings for a moment when they fire. Needs "Muzzle flashes in bounce". |
| IR lights under night vision | IR lights under night vision | on | on / off | | While your night vision is on, infrared illuminators (yours and others') add bounce light. Needs "Flashlights in bounce". |
| Tracers as light | Tracers as light | on | on / off | yes | Tracer rounds light up what they fly past. Can add a little grain at night. Off at the Low preset. |
| Lamps follow their real switch state | Lamps follow their real switch state | on | on / off | | Lamps the game hides for speed (by zone, distance or line of sight) still light the room when their switch is on. Off = such lamps count as switched off. Leave on. |

Shadows from lights (see also "Ray-traced flashlight shadows" and "Shadows from all lamps" above):

| F12 name | cfg key | Default | Range | Preset | What it does |
|---|---|---|---|---|---|
| Shadowed lights per frame | Shadowed lights per frame | 4 | 0 to 16 | yes | How many lights get exact ray-traced shadows at a time: your own lights first, then flashes, moving lights and lamps with a game shadow. 0 = none. |
| Light shadows: screen budget | Light shadows: screen budget | 1 | 0 to 8 | yes | How much of the screen the exact light shadows may cover in total, in screens. The cost grows with it. Your own lights always count. |
| Shadows from all lamps: lamps at most | Shadows from all lamps: lamps at most | 32 | 0 to 64 | yes | How many lamps in view take part in "Shadows from all lamps", strongest and nearest first. |
| Shadows from all lamps: rays per pixel | Shadows from all lamps: rays per pixel | 1 | 1 to 3 | yes | More = less grain where several lamps overlap, more cost. |
| Shadows from all lamps: history (frames) | Shadows from all lamps: history (frames) | 16 | 2 to 64 | | How many frames the lamp shadows are averaged over. More = smoother, slower to follow a change. Leave as is. |
| Light shadows: lights of other players | Light shadows: lights of other players | on | on / off | | Other players' and bots' flashlights and muzzle flashes also get ray-traced shadows (within the budget). |
| Light shadows: own muzzle flash | Light shadows: own muzzle flash | off | on / off | | Your own muzzle flash also casts ray-traced shadows. Off by default: the flash is next to your eye, so its shadows are mostly hidden. |
| Light shadows: fade (s) | Light shadows: fade (s) | 0.25 | 0 to 2 | | How long a light takes to change from the game's shadow to the ray-traced one and back. |
| Light shadows: keep game shadow maps | Light shadows: keep game shadow maps | off | on / off | | Troubleshooting: the game still renders its own shadow for these lights, made invisible (costs as much as without ray tracing). Leave off. |
| Light shadows: gap at held lights (m) | Light shadows: gap at held lights (m) | 0.3 | 0 to 1 | | The shadow ray stops this far before a light held by another living player or bot, so its own body does not black it out. A dead bot's light gets no gap: the body lying on it shadows it. |
| Light shadows: soft edge (m) | Light shadows: soft edge (m) | 0 | 0 to 0.2 | | Size of the light for the shadow edge: 0 = sharp shadows without grain; larger = softer edges with some grain. |
| Light shadows: flash budget | Light shadows: flash budget | 1 | 0 to 8 | yes | Screen budget of short flashes (muzzle flashes, grenades, flashbangs, mines), in screens, kept apart from the budget above so a flash still casts its shadow while your flashlight is on. A flash lasts well under 2 s, so its cost is a short spike. |
| Explosion light shadows | Explosion light shadows | on | on / off | | The flash of modern grenades, mines, artillery and launcher rounds casts ray-traced shadows, so it no longer lights the far side of a wall. Uses the flash budget. |
| Explosion shadow safety | Explosion shadow safety | 0.9 | 0.5 to 1 | | How much of an explosion flash's light its shadow takes out (1 = all of it). Slightly below 1, so a shadow is never darker than the room without the flash. |
| Fire shadows | Fire shadows | on | on / off | yes | Fires, candles and flickering lamps that the game draws without a shadow get ray-traced shadows with what is left of the screen budget, so firelight no longer shines through walls and tents. |

The Lab's ceiling panels (see also "Ceiling panel shadows (Labs)" above):

| F12 name | cfg key | Default | Range | Preset | What it does |
|---|---|---|---|---|---|
| Area-light shadow strength | Area-light shadow strength | 1 | 0 to 1 | | How much of the panels' shadowed light is taken away: 1 = all of it, 0 = none. Lower it if the shadows look too dark. No cost. |
| Area-light panels per frame | Area-light panels per frame | 32 | 0 to 48 | yes | How many of the nearest, brightest panels in view get shadows at a time. 0 = none. |
| Area-light exact panels per pixel | Area-light exact panels per pixel | 3 | 0 to 4 | yes | How many of the panels lighting a spot are traced exactly; the others share one ray. More = less grain where panels overlap, more cost. |
| Area-light checkerboard | Area-light checkerboard | off | on / off | yes | Traces the panel shadows for half the pixels each frame: about half the cost, slower to settle. |
| Area-light history frames | Area-light history frames | 20 | 4 to 60 | | How many frames the panel shadows are averaged over. Leave as is. |
| Area lights: replace the panel shadow maps | Area lights: replace the panel shadow maps | on | on / off | | The Lab's ceiling panels that render their own shadow map get ray-traced shadows instead, and the game stops rendering that shadow map. Needs "Ceiling panel shadows (Labs)". |

Light shafts (see also "Ray-traced light shafts" above):

| F12 name | cfg key | Default | Range | Preset | What it does |
|---|---|---|---|---|---|
| Shaft lamps | Shaft lamps | 4 | 0 to 16 | yes | How many lamps get ray-traced light shafts at a time, brightest and nearest first. 0 = none. |
| Shaft shadow strength | Shaft shadow strength | 1 | 0 to 1 | | How strongly walls and objects block the light shafts (1 = fully, 0 = not at all, as in the game). |
| Shaft start gap (m) | Shaft start gap (m) | 0.1 | 0 to 1 | | The lamp's own housing up to this distance does not block its light shaft. Leave as is. |

Glowing surfaces (see also the three glow settings above):

| F12 name | cfg key | Default | Range | Preset | What it does |
|---|---|---|---|---|---|
| Glow: lights at most | Glow: lights at most | 4 | 0 to 16 | yes | How many glowing surfaces light the room at a time, strongest and nearest first. From 8 on, large ones get softer shadow edges. |
| Glow: screen budget | Glow: screen budget | 1 | 0 to 8 | yes | How much of the screen the light of glowing surfaces may cover in total, in screens. The cost grows with it. |
| More glowing shaders | More glowing shaders | on | on / off | | Glitching screens, glowing decals and cut-out glowing signs count as glowing surfaces too. Next raid. |

## Ray tracing: quality details

Advanced only. Section `[RT: 2. Quality]`. "Light bounces" from this section is shown in group "2. Ray tracing".

| F12 name | cfg key | Default | Range | Preset | What it does |
|---|---|---|---|---|---|
| Checkerboard (half the bounce rays) | Checkerboard GI | on | on / off | yes | Traces half of the bounce-light rays and fills in the rest: much cheaper, slightly softer. Hitch. When the preset changes it during a raid, it applies after the raid. |
| Bounce rays per pixel | GI rays per pixel | 1 | 1 to 4 | yes | More = less grain while moving, about +0.5 ms each. |
| AO rays per pixel | AO rays per pixel | 0 | 0 to 4 | yes | 0 = corner shading comes from the bounce rays; 1 to 4 = extra short rays for finer contact shadows, about +0.15 ms each. |
| Overcast: more rays | Overcast: more rays | on | on / off | | On an overcast day (no direct sun, also in rain) the sun costs almost nothing, so that time goes to more rays: at least 2 corner-shading and 2 reflection rays per pixel, and 2 bounce-light rays while Checkerboard is on. Shade and wet ground settle much faster after you move. Not at the Low preset. Leave on. |
| AO radius (m) | AO radius (m) | 1.0 | 0.05 to 10 | | How far from a wall or object corner shading reaches. |
| Sky light scale | Sky light scale | 1.0 | 0 to 4 | | Brightness of sky light coming in through openings (1 = as the game). |
| Sky light at hit scale | Sky light at hit scale | 1.0 | 0 to 4 | | Brightness of sky light on the surfaces the bounce light comes from. |
| Bounce light distance (m) | GI max distance (m) | 300 | 10 to 3000 | yes | How far from you bounce light is drawn. Beyond it the game's lighting is used. |
| Bounce light fade (m) | GI fade width (m) | 50 | 0 to 1000 | | Over how many metres bounce light fades out before that distance. |
| Brightness limit | Max radiance | 4 | 1 to 10000 | | Limits very bright bounce light to stop flickering bright dots. Leave as is. |
| Bounce ray length (m) | GI max ray length (m) | 200 | 1 to 3000 | yes | How far a bounce ray looks for walls. Anything further counts as open sky. |
| Normal bias (m) | Normal bias (m) | 0.02 | 0 to 0.5 | | Stops surfaces from shading themselves (dark speckles). Leave as is. |
| Bias per metre of distance | Bias per metre of distance | 0.001 | 0 to 0.05 | | The same for far-away surfaces. Leave as is. |
| Ray start (m) | Ray start (m) | 0.03 | 0 to 1 | | Rays ignore anything closer than this. Leave as is. |
| AO from material occlusion | AO from material occlusion | 0 | 0 to 1 | | 1 = bounce light is also darkened by shading painted into the materials (darker look); 0 = rays only. |
| Min object size (m) | Min object size (m) | 0.25 | 0 to 10 | yes | Smaller objects are left out of ray tracing. Larger = less video memory, but small props lose contact shadows. Next raid. |
| Terrain step | Terrain step | 4 | 1 to 16 | yes | Detail of the ground in the rays: one point every N metres. Lower = finer, more video memory. Next raid. |
| Scene: simpler models above N triangles | Scene: simpler models above N triangles | 20000 | 0 to 1000000 | yes | Very detailed objects use a simpler model in the rays (0 = always the full model). Lower = less video memory. Next raid. |
| Scene: memory budget (MB) | Scene: memory budget (MB) | 650 | 100 to 4000 | yes | Video memory planned for the ray-traced scene. A map that needs more still gets ray tracing, with a notice. Next raid. |
| Scopes: bounce light resolution | Scope GI resolution | 0.25 | 0.25, 0.375, 0.5, 0.75, 1 | yes | Resolution of the bounce light inside scopes, as a share of the scope picture per side. Higher = finer, more cost while aiming. Hitch. |
| Scopes: light bounces | Scope GI bounces | 1 | 1, 2 | yes | How many times light bounces inside scopes. |

## Ray tracing: reflections

Advanced only. Section `[RT: 9. Reflections]`. "Ray-traced reflections" from this section is shown in group "2. Ray tracing".

| F12 name | cfg key | Default | Range / choices | What it does |
|---|---|---|---|---|
| Reflection quality | Reflection quality | FollowPreset | FollowPreset, Low, Medium, High, Max | Which surfaces get reflections: Low = only mirror-like ones, Medium and High = more of them, Max = also glossy ones, with less grain. FollowPreset = the Quality preset's level (Custom counts as Medium). More surfaces = more cost. |
| Reflection strength | Reflection strength | 1 | 0 to 2 | How strong reflections are (1 = as strong as the game's own). No cost. |
| Reflection ray length (m) | Reflection ray length (m) | 200 | 10 to 1000 | How far reflections reach. Anything further reflects the sky. |
| Replace game SSR | Replace game SSR | on | on / off | Ray-traced reflections replace the game's screen-space reflections (SSR): while ray tracing is on, SSR is off and its row in Settings > Graphics is greyed out. Your SSR setting is kept and applies again when ray tracing is off. |
| Specular occlusion | Specular occlusion | on | on / off | Removes the game's sky reflection where the sky cannot be seen: under tables and overhangs, in corners, covered spots and rooms the game treats as outdoors. Open areas stay as they are. Works with or without ray-traced reflections. No cost. The Quality preset sets it (on at every preset). |
| Specular occlusion strength | Specular occlusion strength | 1 | 0 to 1 | How much of the hidden sky reflection is removed (1 = all of it, 0 = none). |
| Rain ripple detail | Rain ripple detail | 1 | 0 to 1 | How much of the rain ripples in puddles is kept in ray-traced reflections (the denoiser alone smooths them out). 1 = full, 0 = off. Only while it rains; well under 0.1 ms. |
| Energy-correct reflection strength | Energy-correct reflection strength | on | on / off | Reflections take the physically correct strength for the viewing angle and roughness: rough metal keeps its brightness, glossy floors reflect more at a flat angle and less head-on. Off = the game's own weighting (as in 1.4). No cost. |
| Specular occlusion for semi-gloss | Specular occlusion for semi-gloss | on | on / off | Specular occlusion also covers semi-glossy surfaces (painted metal, sealed floors): no sky shine under shelves, tables and overhangs. Needs "Specular occlusion". No cost. |
| Haze in reflections | Haze in reflections | on | on / off | Far surfaces seen in reflections (puddles, wet streets, windows) get the same haze as when you look at them directly, also in foggy weather. Off = as in 1.4. No cost. |
| Material gloss from the game | Material gloss from the game | on | on / off | Surfaces seen in ray-traced reflections show their own shine (wet concrete, metal and polished floors reflect the sky and the sun), from the game's material values. |

## Ray tracing: sun

Advanced only. Section `[RT: 3. Sun]`.

| F12 name | cfg key | Default | Range | Preset | What it does |
|---|---|---|---|---|---|
| Sun light at GI hits | Sun light at GI hits | on | on / off | yes | Sunlight bounces: sunlit surfaces light up their surroundings. |
| Sun at hit scale | Sun at hit scale | 1.0 | 0 to 4 | | Brightness of bounced sunlight (1 = as the game). |
| Sun shadow strength | Sun shadow strength | 1.0 | 0 to 1 | | How dark the ray-traced sun shadows are. 0 = not used: the sun shadow rays are skipped (about 0.5 to 0.7 ms less) and the game's own shadows stay. |
| Sun apply mode | Sun apply mode | 1 | 0 to 3 | | 1 = added to the game's shadows (keeps player and tree shadows), 2 = replaces them (players lose their sun shadows), 0 = not shown, 3 = as 1 with ray-traced edges always on. Leave at 1. |
| Sun max ray length (m) | Sun max ray length (m) | 500 | 10 to 5000 | yes | Objects further away cast only the game's own sun shadows. |
| Sun skips the no-sun layer | Sun skips the no-sun layer | on | on / off | | On = like the game: some indoor walls and props cast no sun shadow. Leave on. |
| Sun angular radius (deg) | Sun angular radius (deg) | 0.27 | 0 to 5 | | Size of the sun. Bigger = softer shadow edges. |
| Sun shaft strength | Sun shaft strength | 1 | 0 to 3 | | How much dust and haze the sun shafts light up (0 = none). Higher = brighter beams. No cost. |
| Sun shafts at night (moon; reserved, does nothing yet) | Sun shafts at night (moon) | off | on / off | | Reserved for a later version. Does nothing yet. |
| Sun steps reset sun history | Sun steps reset sun history | on | on / off | | When the sun jumps (the switch between day and night, a time skip), the ray-traced sun shadows start fresh instead of smearing from the old position. No cost. |
| Cloud shadows in ray tracing | Cloud shadows in ray tracing | on | on / off | | Moving cloud shadows also darken the ray-traced bounce light and sun shafts, as they darken the game's own sunlight. Very small cost. |
| Cloud shadow strength | Cloud shadow strength | 1 | 0 to 1 | | How dark cloud shadows are in the ray-traced light (1 = as dark as the game's own, 0 = none). No cost. |
| Winter snow sees ray-traced sun shadows | Winter snow sees ray-traced sun shadows | on | on / off | | The snow's glitter is hidden in shade; on = also in the shade that only ray tracing draws. Winter maps only. No cost. |
| Ray-traced shadow edges | Ray-traced shadow edges | off | on / off | | Off by default since 1.5.2: it can draw bright halos or strips where the game's shadow comes from trees, bushes or glass, and make tree shadows flicker. On = sun shadows get the ray-traced edge: sharp where an object touches the ground, softer further from it, without the game's blurry rim. Off = the game's edge. |
| Sun size follows haze | Sun size follows haze | on | on / off | | In haze and fog the sun's shadows get softer, as in real fog; clear days stay crisp. Off = always "Sun angular radius". |
| Hazy sun radius (deg) | Hazy sun radius (deg) | 1.5 | 0.27 to 3 | | How big the sun gets in thick haze (with "Sun size follows haze"). Bigger = softer shadows in fog. |
| Edge blur of the game (texels) | Edge blur of the game (texels) | 3 | 1 to 8 | | For testing. How far the game's own shadow blur reaches. Leave at 3. |

## Ray tracing: troubleshooting and bug reports

Advanced only. Section `[RT: 5. Debug]`. Leave these at their defaults unless you are tracking down a problem.

| F12 name | cfg key | Default | Range / choices | What it does |
|---|---|---|---|---|
| Debug view | Debug view | 0 | 0 to 43 | Replaces the picture with one ray-tracing layer: 0 = normal picture, 1-3 bounce light, 4-5 corner shading, 6-7 sun shadows, 8 normals, 9 depth, 10 motion, 11 denoiser view, 12 colours, 13 indoor areas, 14 lamps only, 15-17 reflections, 18 light shadows, 19 specular occlusion (white = unchanged), 20-22 shadows from all lamps, 23 light shafts, 24 / 28 / 29 Labs ceiling panel shadows, 30-31 sun shafts, 32-33 glowing surfaces, 35 cloud shadows, 36 gloss at ray hits, 37 hands mask, 38 character motion, 39-42 material checks (colour, specular, smoothness, material type), 43 sun detail. 25-27 and 34 are not used; the debug view key skips them. |
| Debug view key | Debug view key | Left Ctrl + F7 | any key | Steps through the debug views, then back to the normal picture. |
| Denoiser debug mode | RR debug | off | on / off | Denoiser debug mode (more video memory; needed for debug view 11). |
| Denoiser validation | RR validation | off | on / off | Denoiser self-checks with messages in the log (slower). |
| Flip motion vectors Y | Flip motion vectors Y | off | on / off | Troubleshooting only. |
| Positive linear depth | Positive linear depth | off | on / off | Troubleshooting only. |
| Flip jitter X | Flip jitter X | off | on / off | Troubleshooting only. |
| Flip jitter Y | Flip jitter Y | off | on / off | Troubleshooting only. |
| Verbose log | Verbose log | off | on / off | Writes more ray-tracing lines to the BepInEx log. |
| Test: clear weather | Test: clear weather | off | on / off | Forces clear weather on your screen only. Off = the raid's real weather comes back. |
| Test: force rain | Test: force rain | off | on / off | Forces full rain on your screen only (surfaces are fully wet after about a minute). Off = the raid's real weather comes back. |
| Test: pause ray tracing | Test: pause ray tracing | off | on / off | The same as the on / off key, as a setting. |
| Capture key | Capture key | not set | any key | For bug reports: press it while you see a ray-tracing fault; the next frames are saved to `BepInEx/SPT-Redstone-captures/` (large: 50 to 150 MB per frame). A notice says when it is saved. |
| Capture note | Capture note | (empty) | text | A short note saved with the next capture. |
| Capture frames | Capture frames | 64 | 1 to 128 | How many frames one capture saves. |
| Test: capture now | Test: capture now | off | on / off | Starts one capture now; switches itself off again. |
| Timeline key | Timeline key | not set | any key | For performance reports: press it in a raid; a GPU timing recording of the next frames is saved to `BepInEx/SPT-Redstone-timelines/`. |
| Timeline frames | Timeline frames | 300 | 30 to 2000 | How many frames one recording covers. |
| Test: timeline now | Test: timeline now | off | on / off | Starts one recording now; switches itself off again. |
| Post-chain timing | Post-chain timing | off | on / off | For performance reports: measures the GPU time of the game's image effects after ray tracing (FSR 4, exposure, bloom, colour filter, sharpening) and writes the averages to the log. Costs a little while on. |
| Capture preset | Capture preset | Full | Full, or the two-frame choice | Full = "Capture frames" frames. The other choice saves 2 frames (about 0.5 GB) for measuring the picture. Every capture also saves the finished picture and the time, weather and camera state. |
| Capture: character mask | Capture: character mask | on | on / off | Captures also save the game's character and first-person mask. Keeps one small texture (about 2 MB) ready. No effect on the picture. |
| Test: explosion effect | Test: explosion effect | (empty) | list of effects | Plays this explosion effect 5 m in front of you (no damage), then resets itself. |
| Test: spawn dynamic light | Test: spawn dynamic light | off | on / off | Places one light 2 m in front of you, then switches itself off. |
| Test: dynamic light kind | Test: dynamic light kind | MuzzleFlash | MuzzleFlash, Explosion, Flare, Fire, TacticalDevice, Vehicle, Switchable, Other, Tracer | The kind of that light. |
| Test: dynamic light frames | Test: dynamic light frames | 2 | 1 to 3600 | How many frames that light stays on. |
| Test: scope view off | Test: scope view off | off | on / off | The scope shows the game's own lighting while ray tracing stays prepared, to compare without a restart. |
| Test: first-person motion from the game hands mask | Test: first-person motion from the game hands mask | off | on / off | For testing: the bounce light tells your own hands and weapon apart from the world by the game's own mask instead of by distance. Applies after a short pause. |

The section `[RT: Test]` (shown in this group) also holds tools for picture tests: a fixed time and weather for comparisons, a held exposure, and a blind A/B comparison with two sets of settings and its own key. They work only while you are the only player in the raid and change nothing at their defaults. "Look diagnostics" (on) writes a few lines about the sky, fog and camera to the log once per raid; it does not change the picture.

Captures and timelines are troubleshooting tools for bug and performance reports. Each one is a folder named after the time (UTC) and the map, in `BepInEx/SPT-Redstone-captures/` or `BepInEx/SPT-Redstone-timelines/`. Captures are large: delete them when the report is done.

## Upscaling: expert and troubleshooting

Advanced only. Section `[FSR: 3. Advanced]`.

| F12 name | cfg key | Default | Range / choices | What it does |
|---|---|---|---|---|
| Infinite depth | Infinite depth | off | on / off | AMD FSR's infinite depth. Off = the camera's real far plane, as the game's own FSR 3 uses. On = no far limit; try it if the edges of distant objects shimmer. |
| Reactive mask | Reactive mask | on | on / off | AMD FSR's reactive mask: keeps particles, smoke, sparks and glass clearer while they move. Used by the FSR 3.1 fallback only; FSR 4 does not use it (no cost then). |
| Detailed FSR log | Detailed FSR log | off | on / off | Writes many extra FSR lines to the BepInEx log every frame. Only for bug reports. |
| FSR device | FSR device | Auto | Auto, Shared with ray tracing, Own device | Where AMD FSR 4 runs. Auto (recommended) = its own device, or the ray-tracing device while "Character motion from ray tracing" is on (the default; no measurable cost). Shared with ray tracing = the device ray tracing uses (about 12 MB less video memory; if ray tracing stops, FSR 4 moves to its own device by itself). Own device = always separate. Applies at the next scene change. |
| Allow unsupported graphics cards (testing) | Allow non-AMD graphics cards | off | on / off | For testing only: lets SPT-Redstone run on a card it does not support. Not supported. Game start. |
| Smooth ratio steps | Smooth ratio steps | on | on / off | A change of the render resolution (FSR mode, Native AA) takes effect between two frames, so no frame is shown without FSR 4. Off = the game's own way: one or two blurry frames at each change. |
| Dynamic resolution context | Dynamic resolution context | on | on / off | FSR 4 keeps one context for every render size up to the mode's size, so a render size change causes no FSR pause and keeps the picture history. Off = a new FSR context for each size (a short pause). |
| Use the game colour buffer | Use the game colour buffer | on | on / off | FSR 4 reads the picture straight from the game's own copy instead of making one more copy each frame. Slightly faster; the picture is the same. |
| Scope picture motion (FG) | Scope picture motion (FG) | on | on / off | While you aim through a scope, frame generation is told how the picture inside the scope moves, so generated frames keep the scope picture steady. |
| Texture sharpness for FSR (mip bias) | Texture sharpness for FSR (mip bias) | on | on / off | Textures are sampled as sharp as AMD recommends for the upscaling factor. Crisper textures at Quality and below; fine patterns may shimmer a little more. |
| Full jitter spread | Full jitter spread | on | on / off | The camera's sub-pixel jitter covers the whole pixel, as AMD's upscaler expects, instead of the game's three quarters. Finer detail and less shimmer on edges and thin lines. |
| FSR 4 in scopes | FSR 4 in scopes | on | on / off | The picture inside magnified scopes is smoothed by FSR 4 instead of the game's own anti-aliasing. Less shimmer in the scope; about 0.7 ms while you aim and 90 MB of video memory during a raid. Set by the Quality preset: off at Low, on from Medium up. |
| Character motion from ray tracing | Character motion from ray tracing | on | on / off | Players, bots and bodies get their motion from the ray-traced character shapes, so FSR 4 and frame generation smear them less while they move. Needs ray tracing with real character shapes; with "FSR device" on Auto, FSR 4 then runs on the shared device. Set by the Quality preset: off at Low, on from Medium up. |
| FSR debug view key | FSR debug view key | Left Ctrl + F8 | any key | Shows AMD's FSR debug view (motion, and how much FSR trusts its history) while it is on. For bug reports. The first use creates the FSR context once more (a short pause). |
| Menu test: FSR 4 row without FSR 4 | Menu test: FSR 4 row without FSR 4 | off | on / off | For testing the mod only. Leave off. |
| Test: step render ratio | `[FSR: Test]` Test: step render ratio | not set | any key | For testing the mod only: each press steps the render resolution and writes one line per step to the log. |

---

## Quality preset values

Picking a preset writes these values once. They stay normal settings. Changing one of them by hand switches the preset to Custom. Picking Custom writes nothing.

| Setting (F12 name) | Low | Medium | High | Max |
|---|---|---|---|---|
| Checkerboard (half the bounce rays) | on | on | off | off |
| Bounce rays per pixel | 1 | 1 | 1 | 2 |
| AO rays per pixel | 0 | 0 | 1 | 2 |
| Light bounces | 1 | 2 | 2 | 2 |
| Bounce light distance (m) | 150 | 300 | 300 | 500 |
| Bounce ray length (m) | 100 | 200 | 200 | 300 |
| Sun max ray length (m) | 300 | 500 | 500 | 1000 |
| Sun light at GI hits | on | on | on | on |
| Lamp bounce | on | on | on | on |
| Lamps per frame | 16 | 32 | 64 | 128 |
| Lamp samples per hit | 1 | 1 | 1 | 1 |
| Lamp range (m) | 40 | 60 | 80 | 80 |
| Shadowed lights per frame | 0 | 4 | 8 | 16 |
| Light shadows: screen budget | 0 | 1 | 2 | 4 |
| Shadows from all lamps | off | off | on | on |
| Shadows from all lamps: lamps at most | 16 | 32 | 32 | 64 |
| Shadows from all lamps: rays per pixel | 1 | 1 | 1 | 2 |
| Area-light panels per frame | 0 | 32 | 32 | 48 |
| Area-light exact panels per pixel | 2 | 3 | 3 | 4 |
| Area-light checkerboard | off | off | off | off |
| Shaft lamps | 0 | 4 | 8 | 16 |
| Sun shafts | Off | Medium | High | High |
| Light shadows: flash budget | 0 | 1 | 2 | 2 |
| Fire shadows | off | on | on | on |
| Glowing surfaces light the room | off | on | on | on |
| Glowing surfaces in reflections | off | on | on | on |
| Glow: lights at most | 0 | 4 | 8 | 16 |
| Glow: screen budget | 0 | 1 | 1.5 | 2 |
| Tracers as light | off | on | on | on |
| Specular occlusion | on | on | on | on |
| Foliage in rays | 0 | 1 | 1 | 1 |
| Foliage LOD | 1 | 1 | 0 | 0 |
| Bounce light leaf range (m) | 20 | 20 | 40 | 0 (any distance) |
| Characters | 0 | 1 | 2 | 2 |
| Character range (m) | 30 | 30 | 60 | 80 |
| Moving doors | on | on | on | on |
| Real shapes of players, bots and bodies | off | on | on | on |
| Real shapes: nearest players and bots | 0 | 4 | 8 | 12 |
| Real shapes: range (m) | 15 | 15 | 25 | 40 |
| Real shape of your weapon and arms | off | on | on | on |
| Real shape of your body | off | on | on | on |
| Terrain step | 4 | 4 | 4 | 2 |
| Min object size (m) | 1 | 0.25 | 0.25 | 0.25 |
| Scene: simpler models above N triangles | 10000 | 20000 | 50000 | 0 (always full) |
| Scene: memory budget (MB) | 500 | 650 | 800 | 1000 |
| Ray tracing in scopes | SunShadows | Full | Full | Full |
| Scopes: bounce light resolution | 0.25 | 0.25 | 0.375 | 0.5 |
| Scopes: light bounces | 1 | 1 | 2 | 2 |
| Cloud shadows in ray tracing | on | on | on | on |
| Material gloss from the game | on | on | on | on |
| Area lights: replace the panel shadow maps | on | on | on | on |
| Sun and surface detail | Off | Half | Half | Half |
| Specular anti-aliasing | off | on | on | on |
| FSR 4 in scopes | off | on | on | on |
| Character motion from ray tracing | off | on | on | on |

Two settings follow the preset while they are set to FollowPreset:

| Setting | Low | Medium | High | Max |
|---|---|---|---|---|
| Denoiser resolution | 75 % | 75 % | full | full |
| Reflection quality | Low | Medium | High | Max |

With the Custom preset, both use the Medium value.

The preset never changes: Ray tracing on / off, Paused, Ray tracing in the hideout, the on / off switches "Ray-traced flashlight shadows", "Ceiling panel shadows (Labs)" and "Ray-traced light shafts", the brightness and look settings (including Lighting look, Weather look, Camera stage and Camera colour), the strength settings, Sun apply mode, the bias values, the denoiser tuning values and the troubleshooting settings.

When you update from an older version, the new preset settings take your preset's values. They do not switch the preset to Custom.

## Settings that do not apply at once

| Setting | When it applies |
|---|---|
| Ray tracing (turning it on) | next game start |
| Load FSR 4 at game start, Load ray tracing at game start | next game start |
| Frame generation (when it was off at game start) | next game start |
| Allow unsupported graphics cards (testing) | next game start |
| Show AMD FSR 4 in the Graphics menu | next time you open Settings |
| Video memory guard | next raid |
| Min object size, Terrain step, Scene: simpler models above N triangles, Scene: memory budget, Foliage LOD | next raid |
| Shadow proxies cast shadows only, More glowing shaders, Ray tracing in scopes (Off frees its video memory) | next raid |
| Game diffuse factor at ray hits, Glass opacity from the material, Bounce albedo from linear texture means, Bounce albedo calibration | next map load |
| Checkerboard, when changed by a preset during a raid | after the raid |
| Checkerboard (by hand), Ray-traced reflections, Denoiser resolution, Async compute, Quality mode in raid | at once, with a short pause |
