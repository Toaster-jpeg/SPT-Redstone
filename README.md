# SPT-Redstone

SPT-Redstone is a BepInEx client mod for SPT (Single Player Tarkov). It adds three things on AMD Radeon RX 9000 graphics cards:

- **Ray-traced lighting**, cleaned up by AMD FSR Ray Regeneration.
- **AMD FSR 4 upscaling** in place of the game's FSR 3.
- **AMD FSR frame generation** and **AMD Anti-Lag 2** (both on by default).

Everything runs on your own PC and only changes your own picture. It does not change gameplay, the server or other players.

## Features

**Ray tracing** (rays are traced on the graphics card, then denoised by AMD FSR Ray Regeneration):

- **Indirect light (global illumination):** light bounces off walls, floors and objects. Rooms, covered areas and canyons get light from sunlit ground and lamp-lit rooms nearby. You can set 1 to 4 bounces.
- **Ambient occlusion:** soft shading in corners and where objects meet.
- **Sun shadows:** ray-traced sun shadows on top of the game's own. They are sharper and reach further.
- **Reflections:** real reflections of the surroundings on smooth surfaces such as wet floors, puddles, polished stone and metal. They replace the game's sky-only reflections. Rough surfaces keep the game's own look, but lose their pale sky sheen where the sky cannot be seen (under tables, shelves and overhangs).
- **Rain:** while it rains, more surfaces get ray-traced reflections as they get wetter, and the rain ripples in puddles stay visible.
- **Lamps and light sources:** the map's lamps add bounce light. So do glowing signs and screens, muzzle flashes, explosions, signal flares and flashlights (yours, other players' and bots'). At night a light grid picks the lamps that matter most for each spot, which keeps lamp light smooth.
- **Shadows from lights:** your flashlight and weapon light cast sharp ray-traced shadows of everything in the beam. So do muzzle flashes, grenades, flares, other players' lights and nearby lamps. With "Shadows from all lamps" (on at High and Max), every lamp and fire in view casts shadows, also the many the game draws without any.
- **Light shafts:** the glowing dust halos and light cones of the brightest lamps near you stop at walls and shelves instead of shining through them.
- **Sun shafts:** soft beams of sunlight through windows, doorways and trees, cut by walls and leaves and matched to the game's fog.
- **Glowing surfaces:** screens, exit signs, chemlights and other glowing surfaces softly light the walls and floors in front of them, with real shadows, and glow in ray-traced reflections.
- **Explosions and fires:** the flash of grenades, mines, artillery and launcher rounds casts ray-traced shadows, and so do fires, candles and flickering lamps the game draws without a shadow. Fires lit during the raid, vehicle lights, rocket hits, distant shooters, infrared lights under night vision and (from the Medium preset up) tracer rounds add light too.
- **Scopes:** magnified scopes get ray-traced lighting too, so the picture in the lens matches the one around it.
- **The Lab:** the ceiling light panels cast soft shadows under desks and behind pillars, and no longer light up rooms through walls.
- **Glass:** windows, glass doors and car glass are part of the ray-traced scene. Light through glass is dimmed a little, and reflections show the glass.
- **Foliage, characters and doors:** leaves block light. Players, bots and bodies block light with their real body, gear and weapon shape, and get contact shading. Your own weapon, arms and body are in the scene too. Doors update the lighting when they open and close.
- **Hideout:** bounce light, corner shading, lamp light and flashlight shadows in your hideout. They follow the generator, upgrades and lighting levels.
- **Lighting look:** Realistic (default) gives real shade under roofs, vehicles and in alleys, and colour that bleeds from brick and grass. Game keeps the ray-traced light close to the game's own brightness; Balanced is in between. Players and bots keep the game's look, and dark places never get darker than the game's own lighting.
- **Sun and surface detail:** the sun shades round shapes like a real sun, surfaces get a faint natural sheen, leaves glow against a low sun, and rough metal reflects its surroundings. Shiny bumpy surfaces no longer sparkle or shimmer.

**Camera and weather:**

- **Camera stage:** SPT-Redstone's own camera in raids: exposure that adapts both ways (never brighter at night), a soft lens glow around bright lights, lamps and sunsets that keep their colour, and no colour bands. Neutral colour (like a photo camera) or the game's own colour filter.
- **Weather look:** foggy weather looks foggy on every map, rain and snow haze the air a little, and on partly cloudy days the sun is at full strength between the clouds. Reflections and sun shadows follow the haze too.

**AMD FSR 4 upscaling:**

- Replaces the game's "FSR 3.0" row in Settings > Graphics with "AMD FSR 4".
- Modes: Native AA, Quality, Balanced, Performance and Ultra Performance. Native AA renders at full resolution and uses FSR 4 only to smooth edges.
- An "AMD FSR 4 sharpness" row in the same menu.
- You can set separate modes for raids and for the hideout and menus.
- FSR 4 also smooths the picture inside magnified scopes, and moving players and bots smear less.

**Frame generation and latency:**

- AMD FSR frame generation shows about twice as many frames on screen. It can run on the graphics card's async compute queue.
- AMD Anti-Lag 2 lowers input delay. It works with or without frame generation.

## Requirements

| | |
|---|---|
| Graphics card | AMD Radeon RX 9000 series (RDNA 4): RX 9060 XT 8/16 GB, RX 9060, RX 9070 GRE, RX 9070, RX 9070 XT (and the Radeon AI PRO R9700); 8 GB cards use lighter defaults (see below). Other cards are not supported: on any other card the mod switches itself off and the game runs as normal. |
| Driver | AMD Software: Adrenalin Edition 25.12.1 or newer |
| Operating system | Windows 11 |
| Game | SPT 4.1.6 (Escape from Tarkov 0.16.9.5), running on DirectX 11 (the game's default) |
| Runtime | Microsoft Visual C++ 2015-2022 Redistributable (x64) |
| Video memory | Ray tracing needs about 1 GB of free video memory in a raid at Medium. A new install starts ray tracing at Medium on 12 GB and 16 GB cards and at Low on 8 GB cards (RX 9060 XT 8 GB, RX 9060). You can pick any preset; on a 12 GB or 8 GB card, a preset above its starting one shows a notice that it can run out of video memory and cause stutter or crashes (at your own risk). |

Fika 2.4.6 works. SPT-Redstone is a client mod: install it on each player's PC. The SPT server needs nothing. Do not install it on a Fika headless client.

Ray tracing and FSR 4 are for the flat screen. In VR the game's own lighting and upscaling are used.

## Install

1. Close the game.
2. Remove mods that change the same parts of the game (see [Other mods](#other-mods)).
3. Extract the release zip into your SPT folder (the folder that contains `EscapeFromTarkov.exe` and `BepInEx`). Allow it to overwrite files.

You should now have:

```
BepInEx/plugins/SPT-Redstone/SPT-Redstone.dll
BepInEx/plugins/SPT-Redstone/rt/
BepInEx/plugins/SPT-Redstone/fg/
BepInEx/patchers/RedstoneFG.Preloader.dll
```

4. Start the game. On a new install, the first start picks **AMD FSR 4** Quality in **Settings > Graphics** if no upscaler is picked there yet. Otherwise pick an AMD FSR 4 mode there yourself.
5. After a new install, ray tracing is on at Medium (Low on 8 GB cards), and frame generation and Anti-Lag 2 are on. In raids FSR 4 renders at Quality. You can change all of this in the Graphics menu or with **F12** > **SPT-Redstone**. An existing settings file keeps your own choices.

The Graphics menu has the "Lighting", "Ray tracing" and "Frame generation" rows, and you can change them there.

**Updating from 1.0.0 or 1.2.0:**

1. Close the game.
2. Delete the folder `BepInEx/plugins/SPT-Redstone/`. This also removes the old `fsr/` folder: FSR 4 now runs in SPT-Redstone's own code in `rt/`.
3. Extract the new zip into your SPT folder, as above.

Your settings file `BepInEx/config/spt.redstone.cfg` is kept. Settings that have new names move over by themselves. New settings start at their defaults, and the new preset rows take the values of your Quality preset. See [CHANGELOG.md](CHANGELOG.md) for everything that changed.

## Uninstall

1. Close the game.
2. Delete the folder `BepInEx/plugins/SPT-Redstone/`.
3. Delete the file `BepInEx/patchers/RedstoneFG.Preloader.dll`.
4. Optional: delete the settings file `BepInEx/config/spt.redstone.cfg`.

The game's own graphics settings file stays valid without the mod. If AMD FSR 4 was picked, the game uses its own FSR 3 in the same quality mode.

## Settings

### F12 menu

Press **F12** in the game and open **SPT-Redstone**. Four groups are shown:

| Group | What is in it |
|---|---|
| 1. Upscaling (FSR 4) | FSR 4 on / off, quality mode in raids, sharpness, status |
| 2. Ray tracing | Ray tracing on / off, Quality preset, light bounces, reflections, ray tracing in the hideout, flashlight shadows, shadows from all lamps, Labs ceiling panel shadows, light shafts, glowing surfaces, ray tracing in scopes, sun shafts, weather look, camera stage, camera colour, lighting look, sun and surface detail, on / off compare key, status |
| 3. Frame generation and Anti-Lag | Frame generation on / off, off in scopes, status, Anti-Lag 2 |
| 4. Overlay and notices | Overlay on / off and its key, FSR status line, on-screen notices |

Tick **Show advanced** in the F12 window to see every other setting. Most of them are set by the Quality preset, and most players never need them. All settings are saved in `BepInEx/config/spt.redstone.cfg`. The full list is in [docs/SETTINGS.md](docs/SETTINGS.md).

### Ray tracing presets

The Quality preset sets how much detail ray tracing traces. It is the same as the "Lighting" row in Settings > Graphics.

| Preset | What changes | Rough cost |
|---|---|---|
| Low (default on 8 GB cards) | Half the bounce rays, 1 bounce, shorter rays, 16 lamps, no leaves or characters in the rays, no light shadows, light shafts, Labs panel shadows, sun shafts, glowing-surface light or tracers; sun and surface detail off, no specular anti-aliasing, no FSR 4 in scopes or character motion; only sun shadows in scopes | about 4-5 ms (estimate) |
| Medium (default on 12 and 16 GB cards) | 2 bounces, 32 lamps, leaves and nearby characters in the rays, real shapes for the 4 nearest characters, shadows for 4 lights at a time, light shafts for 4 lamps, sun shafts (Medium), light from 4 glowing surfaces, tracers, sun and surface detail (Half), full ray tracing in scopes | about 6-7.5 ms |
| High | Full-rate bounce rays, extra corner-shading rays, 64 lamps, more characters (8 with real shapes), more reflective surfaces, shadows from all lamps, light shafts for 8 lamps, sharper sun shafts, 8 glowing surfaces, 2 bounces in scopes | about 9-11 ms (estimate) |
| Max | 2 bounce rays and 2 corner-shading rays per pixel, longer rays, 128 lamps, 12 characters with real shapes, light shafts for 16 lamps, 16 glowing surfaces, full scene detail | about 12-15 ms (estimate) |

The costs are ray-tracing GPU time per frame on an RX 9070 XT at 3440x1440 with FSR 4 Quality (render size 2293x960). Medium was measured in raids; Low, High and Max are estimates. Dense forest and busy night scenes cost more. Frame generation roughly doubles the frames shown on screen.

The preset never changes the looks: Lighting look, Weather look, Camera stage and Camera colour stay as you set them.

If you change one of the detail settings yourself, the preset shows **Custom**. Some parts of a preset change (scene detail, checkerboard) apply from the next raid.

### Settings > Graphics

SPT-Redstone adds or changes these rows in the game's Settings > Graphics:

| Row | Choices | Notes |
|---|---|---|
| AMD FSR 4 | Off, Native AA, Quality, Balanced, Performance, Ultra Performance | Replaces the game's "FSR 3.0" row. DLSS and FSR 2 work as before. |
| AMD FSR 4 sharpness | 0 to 1 | Sharpening after upscaling. No cost. |
| Lighting | Off, Low, Medium, High, Max (Custom when you changed a detail setting) | Off pauses ray tracing and shows the game's own lighting. It stays loaded, so switching back is instant. |
| Ray tracing | On, Off (next game start) | Off turns ray tracing off at once and for the next game start. |
| Frame generation | Off, On | Shows "On (after restart)" when frame generation was not loaded at this game start. Needs an AMD FSR 4 mode. |
| Anti-Lag 2 | Off, On | Applies at once. |

The "Lighting" and "Ray tracing" rows appear only when ray tracing was switched on at game start. If your driver has no FSR 4, the upscaler row is named "AMD FSR 3.1" and uses FSR 3.1.

### Hotkeys

| Keys | What it does |
|---|---|
| Left Ctrl + F4 | Shows or hides the overlay: FSR 4 state, ray-tracing state and cost, frame rate, video memory |
| Left Ctrl + F6 | Switches ray tracing off and on again, to compare it with the game's own lighting. Every game start begins with it on. |
| Left Ctrl + F5 | Switches between FSR 4 and the game's own FSR 3, to compare them. Every game start begins with FSR 4. |

You can change all keys in F12. The FSR compare key is under "Show advanced".

## Known issues

- **Pop-in and level-of-detail changes** of objects, trees and shadows in the distance come from the game itself. SPT-Redstone does not cause them.
- **First raid start.** The first raid start of a game session prepares the denoiser and the GPU pipelines. This takes a few seconds. Every raid load also builds the ray-traced scene behind the loading screen.
- **Overlays and injectors** such as post-processing injectors and RivaTuner Statistics Server (RTSS) have not been tested. If something breaks, try without them first.
- **Supersampling.** Ray tracing pauses while Settings > Graphics > Resampling is above 1x. A notice says so.
- **High-quality color.** Ray tracing needs the game camera to render in HDR. It pauses with a notice if it does not (Settings > Graphics > High-quality color, or another mod that changes the camera).
- **Shade with the Realistic look.** Shaded areas under roofs and in alleys are darker than with the game's own lighting. If you prefer the old look, set "Lighting look" to Balanced or Game in F12.
- **Fog in Fika.** With "Weather look" on Follow weather, you see thicker fog than players without SPT-Redstone. Set it to Game to see the game's own fog.
- **Thermal vision.** Ray tracing pauses while thermal vision is on (setting "Pause GI and reflections under thermal", Show advanced).
- **Magnified scopes.** Ray tracing in scopes costs about 1 ms while you aim. Set "Ray tracing in scopes" to Sun shadows or Off in F12 if you need the frames.
- **The Lab** costs more than other maps: the ceiling panel shadows take about 0.8 ms. Switch off "Ceiling panel shadows (Labs)" in F12 if you need the frames.
- **Hideout.** After a customization change, the hideout shows the game's own lighting for about 2 seconds while the ray-traced scene is read again. If another mod adds objects to the hideout, use "Rebuild hideout scene" in F12 (Show advanced).
- **Frame generation in scopes.** Generated frames can smear in magnified scopes. Switch on "Frame generation off in scopes" in F12 if that bothers you.
- **Video memory.** If a map needs more video memory than the preset plans for, a notice tells you. If the game stutters, pick a lower Lighting preset or lower Texture quality. On a card under 16 GB, ray tracing stays off for a raid where too little video memory is free (a notice says so); your settings are not changed.
- **Debug view.** Left Ctrl + F7 steps through ray-tracing debug views (single layers in false colour). If you see one by accident, press Left Ctrl + F7 until the normal picture returns, or set "Debug view" to 0 in F12 (Show advanced).

On-screen notices explain why a part of the mod is off or paused. The full detail is in `BepInEx/LogOutput.log`. Include that file in bug reports.

## Other mods

SPT-Redstone replaces the game's FSR 3 upscaling pass and adds to the game's lighting. If another mod changes the same game functions, the matching part of SPT-Redstone stays off for that session, and a notice names the other mod. Remove one of the two.

## Building from source

See [docs/BUILDING.md](docs/BUILDING.md). [docs/HOW-IT-WORKS.md](docs/HOW-IT-WORKS.md) gives a short technical overview.

## Source layout

| Path | What |
|---|---|
| `plugin/` | The C# BepInEx plugin `SPT-Redstone.dll`. `src/Host` holds start-up, settings layout, overlay and notices. `src/RT` holds the ray-tracing module, `src/FSR` the FSR 4 module, `src/FG` frame generation and Anti-Lag 2. |
| `native/ToastRT/` | The native ray-tracing library `ToastRT.dll`: `native/` (C++), `shaders/` (HLSL compute shaders), `build/`, `third_party/` |
| `native/RedstoneFG/` | The native frame generation and Anti-Lag 2 library `RedstoneFG.dll` |
| `preloader/` | The BepInEx patcher `RedstoneFG.Preloader.dll`. It loads RedstoneFG before Unity creates its swap chain. |
| `docker/` | Dockerfile for the build toolchain |
| `docs/` | Documentation |
| `build.sh` | Top-level build script |

## Licence

SPT-Redstone is free software under the GNU General Public License, version 3 only (GPL-3.0); see [LICENSE](LICENSE). Its code is SPT-Redstone's own. The release also contains unchanged runtime files from AMD (FidelityFX SDK: FSR 4 upscaler, FSR Ray Regeneration, frame generation, MIT) and Microsoft (DirectX 12 Agility SDK runtime). These and their licences are listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

Copyright (C) 2026 Toaster-jpeg. Source: https://github.com/Toaster-jpeg/SPT-Redstone

This program is distributed in the hope that it will be useful, but WITHOUT ANY WARRANTY; without even the implied
warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the GNU General Public License for more details.

SPT-Redstone is not affiliated with or endorsed by AMD, Microsoft, Battlestate Games, SPT or Fika. AMD, Radeon, FidelityFX and FSR are trademarks of Advanced Micro Devices, Inc.
