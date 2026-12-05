# Changelog

## 1.5.4 - 2026-12-05

For SPT 4.1.6 (Escape from Tarkov 0.16.9.5) on every AMD Radeon RX 9000 series card (RDNA 4).

**Updating from 1.5.3:** close the game and extract the new zip into your SPT folder, overwriting the old files. Your settings file is kept.

### Fixes

- **Scopes: the world around the scope no longer goes dark while aiming.** The scope camera has its own copy of the game's screen-space reflections (SSR), and it stayed on, at your SSR setting, while ray tracing was on. When aiming, it was applied on top of the ray-traced reflections and darkened everything outside the scope, wet ground most of all.
- **The game's SSR is now off while ray tracing is on, and greyed out in Settings > Graphics.** Ray-traced reflections replace it. Your SSR setting is kept and applies again when ray tracing is off. "Replace game SSR" (on by default) controls this.

## 1.5.3 - 2026-12-05

For SPT 4.1.6 (Escape from Tarkov 0.16.9.5) on every AMD Radeon RX 9000 series card (RDNA 4): RX 9060 XT 8 GB and 16 GB, RX 9060, RX 9070 GRE, RX 9070, RX 9070 XT, and the Radeon AI PRO R9700.

**Updating from 1.5.2:** close the game and extract the new zip into your SPT folder, overwriting the old files. Your settings file is kept.

### Changes

- **Every Radeon RX 9000 card is supported:** the 8 GB RX 9060 XT, the RX 9060 and the 12 GB RX 9070 GRE now get FSR 4, ray tracing, frame generation and Anti-Lag 2. Before, SPT-Redstone needed 16 GB of video memory. On any other card the mod switches itself off, as before.
- **New defaults for a new install:**
  - Ray tracing starts at **Medium** on 12 GB and 16 GB cards and at **Low** on 8 GB cards.
  - **Frame generation** and **AMD Anti-Lag 2** are on. Before, both were off.
  - **FSR 4 renders at Quality in raids** on every card. Before, raids followed the Graphics menu's mode.
  - On the first start, the mod picks **AMD FSR 4 Quality** in Settings > Graphics, but only if no upscaler is picked there yet.
  - An existing settings file is not changed. Your saved preset, frame generation, Anti-Lag 2 and FSR 4 mode stay as they are.
- **12 GB and 8 GB cards:** you can pick any preset or setting. Above the card's starting preset (Medium on 12 GB, Low on 8 GB), a notice warns that it can run out of video memory and cause stutter or crashes, at your own risk. 16 GB cards never get this notice.
- **Video memory check:** on a card under 16 GB, ray tracing stays off for any raid where too little video memory is free, so the game is never pushed into slow shared memory. A notice says so, and your settings are not changed.
- The test setting "Allow on cards under 16 GB (testing)" is no longer needed and is hidden.

### Fixes for rain and overcast weather

- **Shade no longer grows and shrinks as you move:** the game's own SSAO only sees what is on screen. That made the dark areas under vehicles and in corners grow and shrink with distance. It is now switched off while ray-traced corner shading is on. Your SSAO setting comes back when ray tracing is off. New setting "Replace game SSAO", on by default. "AO strength" now takes effect with it too.
- **Calmer picture after camera moves:** the denoiser now gets an average of every traced ray instead of a fixed pattern that kept about half of them at Medium. Wet-ground reflections and dark areas settle much faster and no longer shimmer while you turn.
- **More rays when overcast:** with no direct sun, the sun's ray tracing costs almost nothing. That time now goes to more corner-shading and reflection rays, and at Medium also bounce-light rays. New setting "Overcast: more rays", on by default. Not at the Low preset.
- **Less dark in rain and overcast:** the Balanced and Realistic looks now ease toward the game's own look on overcast days, as they already did in fog. Clear and partly cloudy days are not affected. New setting "Lighting look: when overcast, ease toward the Game look", 1 by default.

## 1.5.2 - 2026-12-05

For SPT 4.1.6 (Escape from Tarkov 0.16.9.5) on AMD Radeon RX 9060 XT 16 GB, RX 9070 and RX 9070 XT.

**Updating from 1.5.0 or 1.5.1:** close the game and extract the new zip into your SPT folder, overwriting the old files. Your settings file is kept.

### Fixes

- **Real sun shading is back on by default:** sunlit trees and grass now match the game, and rounded objects get softer light. If 1.5.1 had switched it off in your settings file, it is switched back on once at the first start of 1.5.2. If you had turned it off yourself, it stays off. It is under F12 > "Show advanced" > "RT: 10. Camera and light".
- **No more bright halos around rocks or flickering tree shadows:** "Ray-traced shadow edges" is now off by default. It could draw bright halos or strips where the game's shadow comes from trees, bushes or glass. Your settings file is switched to off once at the first start of 1.5.2; if you turn it on again, it stays on (F12 > "Show advanced" > "RT: 3. Sun").
- **Scopes:** regular scopes are no longer mistaken for thermal scopes: ray tracing in the scope and the picture around it stay correct while aiming.
- **Faster bounce light in forests:** Customs' forests (and other maps with many see-through shadow meshes) cost less frame time.

## 1.5.1 - 2026-12-05

1.5.1 was not released on its own: its fixes come with 1.5.2, and its change to "Sun detail: real sun shading" (below) is undone there.

For SPT 4.1.6 (Escape from Tarkov 0.16.9.5) on AMD Radeon RX 9060 XT 16 GB, RX 9070 and RX 9070 XT.

**Updating from 1.5.0:** close the game and extract the new zip into your SPT folder, overwriting the old files. Your settings file is kept.

### Fixes

- **Sun shadow strength:** the slider now blends smoothly over its whole range. Before, the shade jumped brighter between 49 % and 50 %.
- **Glass-block windows:** the light patches that glass-block windows throw onto floors and walls are no longer cut into straight strips.
- **Dry ground:** no more blue or white blotches on dry roads and smooth stains in sunny weather. Puddles in the rain keep their reflections.
- **Trees:** less flicker on leaves in sunlight.

### Changed

- **"Sun detail: real sun shading" is off by default for now.** It makes sunlit leaves and ground darker than they should be, and the cause is not fixed yet. Your settings file is switched to off once at the first start of 1.5.1 if it still had the old default (on). If you turn it on again afterwards, it stays on. It is under F12 > "Show advanced" > "RT: 10. Camera and light".

## 1.5.0 - 2026-12-05

For SPT 4.1.6 (Escape from Tarkov 0.16.9.5) on AMD Radeon RX 9060 XT 16 GB, RX 9070 and RX 9070 XT.

Versions 1.3 and 1.4 were not released on their own. Everything they brought is part of 1.5.0 and listed here, so this entry covers all changes since 1.2.0. Some F12 descriptions say "as in 1.3" or "as in 1.4": that means the look before the change.

**Updating from 1.0.0 or 1.2.0:** close the game, delete the folder `BepInEx/plugins/SPT-Redstone/`, then extract the new zip into your SPT folder. Your settings file is kept. Settings that have new names move over by themselves. New settings start at their defaults, and the new preset rows take your preset's values.

### Highlights

- New camera and light: SPT-Redstone's own camera (exposure, glow, colour), a more natural lighting look, finer sun and surface detail, and weather that looks like the sky.
- Sun shafts, light from glowing surfaces, shadows from explosions and fires, and ray tracing inside magnified scopes.
- Many more light sources, and FSR 4 inside scopes with less smearing on moving characters.
- Smoother raid starts and a faster Woods.
- SPT-Redstone is now entirely its own code.

### New: camera and light

New F12 rows in "2. Ray tracing": "Weather look", "Camera stage", "Camera colour", "Lighting look" and "Sun and surface detail". The other settings of this part are under "Show advanced", in the section "RT: 10. Camera and light".

- **Camera stage:** SPT-Redstone's own camera replaces the game's exposure, glow and colour filter in raids.
  - The exposure adapts both ways. By day it may lift dark interiors a little; at night it never brightens.
  - The eye adaptation runs at the same speed at any frame rate.
  - Bright lights get a soft lens glow instead of a haze over everything bright.
  - Lamps and sunsets keep their colour, and night skies and fog show no colour bands.
  - "Camera colour": Neutral (default, like a photo camera) or Game (the game's own colour filter).
  - Night vision, thermal vision, menus and the hideout keep the game's camera. It costs slightly less than the game's own camera.
- **Lighting look:** Game, Balanced or Realistic (default).
  - Realistic gives real shade under roofs, vehicles and in alleys, and colour that bleeds from brick and grass onto nearby surfaces.
  - Game is the look of earlier versions. Balanced is in between.
  - Players and bots keep the game's look, so they stay easy to see. Dark places never get darker than the game's own lighting. In fog the look moves toward Game, because fog light comes from all around.
  - No cost. The Quality preset never changes it.
- **Sun and surface detail:** Off, Half (default) or Full.
  - The sun shades round shapes and the ground like a real sun.
  - Dark walls and props get the faint sheen real surfaces have, instead of looking ink-black.
  - Leaves and grass glow when you look toward a low sun.
  - Rough metal, painted metal and wet rough ground reflect the colour of their surroundings instead of the grey sky.
  - About 0.1 to 0.2 ms. Off at the Low preset, Half above.
- **Weather look:** Follow weather (default) or Game.
  - Foggy weather looks foggy on every map. Fog never gets thicker than about 150 m of visibility.
  - Rain and snow haze the air a little.
  - On partly cloudy days the sun is at full strength between the clouds.
  - Only your own picture changes. In Fika, players without SPT-Redstone see the game's thinner fog.
- **Shiny surfaces no longer sparkle:** wet asphalt, corrugated metal, gravel and bolts stop glittering and shimmering ("Specular anti-aliasing"). About 0.1 ms. Off at the Low preset.
- **Reflections:**
  - Reflection strength follows the viewing angle and the roughness, as with real surfaces. Rough metal keeps its brightness; glossy floors reflect more at a flat angle.
  - Far surfaces seen in reflections get the same haze as when you look at them directly, also in fog.
  - Semi-gloss surfaces such as painted metal and sealed floors also lose their sky shine under shelves, tables and overhangs.
- **Sun shadows:**
  - Ray-traced shadows get a natural edge: sharp where an object touches the ground, softer further from it.
  - In haze and fog the sun's shadows get softer; clear days stay crisp.
- Bounce light takes the true average colour of each texture, so it is a little brighter and more accurate.

### New: ray-traced light

- **Sun shafts:** soft beams of sunlight through windows, doorways and trees, cut by walls and leaves and matched to the game's own fog. Off at night and when it is fully overcast. F12 row "Sun shafts" (Off, Medium, High); the preset sets it.
- **Glowing surfaces:** screens, exit signs, chemlights and other glowing surfaces without a lamp of their own softly light the walls, floors and desks in front of them, with real shadows. Lamps, screens and signs also glow in ray-traced reflections instead of showing dark. Off at the Low preset.
- **Shadows from explosions and fires:** the flash of grenades, mines, artillery and launcher rounds casts ray-traced shadows, so it no longer lights the far side of a wall. Fires, candles and flickering lamps that the game draws without a shadow get shadows too, so firelight no longer shines through walls and tents. Short flashes have their own screen budget, so a flash still casts its shadow while your flashlight is on.
- **Ray tracing in scopes:** magnified scopes get ray-traced lighting, so the picture in the lens matches the one around it. F12 row "Ray tracing in scopes": Off, Sun shadows or Full (about 1 ms while you aim). No cost while you are not aiming.
- **More light sources:**
  - Fires, candles, gas lamps and garlands that are lit later in the raid, or that the map's lamp list missed, light up their surroundings.
  - The lights of the BTR and of the airdrop plane add bounce light.
  - Rocket launcher hits light up their surroundings for a moment.
  - Shooters more than 20 m away and out of view still light their surroundings for a moment when they fire.
  - While your night vision is on, infrared lights (yours and other players') add bounce light.
  - Glitching screens, glowing decals and cut-out glowing signs count as glowing surfaces.
  - Tracer rounds light up what they fly past. On from the Medium preset up.
- **Better lighting:**
  - Moving cloud shadows also darken the ray-traced bounce light and the sun shafts.
  - Surfaces seen in ray-traced reflections show their own shine, for example wet concrete, metal and polished floors.
  - Dirty and tinted windows block as much light in ray tracing as the game draws them blocking.
  - The game's shadow-only stand-in models no longer bounce light, so walls no longer appear twice in the bounce light.
  - When the sun jumps (between day and night, or after a time skip), the sun shadows start fresh instead of smearing.
  - On maps where the game adds an extra sky glow, it is left out while ray-traced bounce light is drawn.
  - On winter maps, the snow's glitter is also hidden in the shade that only ray tracing draws.
  - The Lab's ceiling panels that render their own shadow map get ray-traced shadows instead.
  - Lamps that the game hides for speed still light the room while their switch is on.
- Ray tracing pauses while thermal vision is on, because the thermal picture replaces the lighting. A setting keeps it running if you prefer.

### FSR 4 and frame generation

- FSR 4 runs inside SPT-Redstone's own `rt/ToastRT.dll`. The `fsr/` folder of older versions is no longer used.
- SPT-Redstone ships AMD's FSR 4.1.2 upscaler. The choice between two FSR 4 runtimes is gone.
- **FSR 4 in scopes:** the picture inside magnified scopes is smoothed by FSR 4 instead of the game's own anti-aliasing. Less shimmer; about 0.7 ms while you aim. Off at the Low preset.
- **Character motion:** players, bots and bodies get their motion from the ray-traced character shapes, so FSR 4 and frame generation smear them less while they move. Off at the Low preset.
- Textures are sampled as sharp as AMD recommends for the upscaling factor, and the camera's sub-pixel jitter covers the whole pixel. Finer detail and less shimmer on edges and thin lines.
- Changing the FSR mode or Native AA no longer shows blurry frames or causes an FSR pause.
- FSR 4 reads the picture straight from the game's own copy: slightly faster, same picture.
- While you aim through a scope, frame generation is told how the scope picture moves, so generated frames keep it steady.
- FSR settings use AMD's names: Upscaler (FSR 4 / FSR 3.1), Sharpness, Native AA, Infinite depth, Reactive mask, Detailed FSR log. Your values move over by themselves.
- New defaults for settings you never changed: Sharpness 0.2 (no sharpening at Native AA unless you set it) and Infinite depth off.
- Removed the troubleshooting settings Jitter scale, Flip jitter X / Y and Motion vector jitter cancellation, and an unused VR setting.
- FSR 4 no longer builds the reactive mask, which only FSR 3.1 uses: a little less GPU time and video memory.
- New key Left Ctrl + F8 (Show advanced) shows AMD's FSR debug view, for bug reports.

### Raid start and speed

- The ray-traced scene is read as soon as the map has loaded, behind the loading screen, in small steps. This removes most of the short hitches when a raid starts.
- Woods: a slowdown in dense forest is fixed. Ray tracing there takes about 2 ms less per frame.
- With "Sun shadow strength" at 0, the sun shadow rays are skipped: about 0.5 to 0.7 ms less.
- The new camera saves a little GPU time compared with the game's own exposure and glow.

### Fixes

- A dead bot's weapon light no longer washes out the room. The body lying on the light now shadows it, as the game's own shadow does.
- The ray-traced shade of bots and bodies near you no longer pops in and out when they stand at certain distances.
- Under trees, bright lines and outlines around trunk and branch shadows are gone, and the tree shadows no longer blink. Tree shadows are the game's own again.
- Rough, dry ground no longer looks white or shiny, like snow, in bright sunshine with ray-traced reflections on.
- Corners are no longer darkened twice while the game's own SSAO is on. "AO strength with game SSAO" now defaults to 0.5; if you never changed it, it moves from 1.0 to 0.5 once.
- The game's own eye adaptation (used while the camera stage is off) runs at the same speed at any frame rate. Before, it was twice as fast at 120 fps as at 60.
- Mods that change the same game functions are detected for any mod: the matching part of SPT-Redstone stays off with a notice.
- VR is detected from the camera: ray tracing and FSR 4 stay off in VR.

### Own code

- SPT-Redstone has been rewritten from scratch as our own code, from our own specifications. This includes the FSR 4 upscaling. The only third-party files in the release are AMD's and Microsoft's runtime files, shipped unchanged (see THIRD-PARTY-NOTICES.md).
- The light shafts of lamps are drawn by SPT-Redstone's own shader code. They still match the game's own light shafts.
- The spot-light pattern of the game's lamps is read from the running game. SPT-Redstone no longer contains a copy of it.

### Performance

- Ray-tracing cost per frame on an RX 9070 XT (FSR 4 Quality at 3440x1440): Low about 4-5 ms, Medium about 6-7.5 ms (default), High about 9-11 ms, Max about 12-15 ms. Medium is measured; the others are estimates.
- Costs of single parts: sun shafts about 0.1 to 0.3 ms by day; sun and surface detail 0.1 to 0.2 ms; specular anti-aliasing about 0.1 ms; ray tracing in scopes about 1 ms and FSR 4 in scopes about 0.7 ms while you aim; character motion up to about 0.25 ms with characters on screen; tracers up to about 0.1 ms in a firefight.
- New debug views 30 to 43 (Left Ctrl + F7): sun shafts, glowing surfaces, cloud shadows, gloss, the hands mask, character motion, material checks and sun detail.

## 1.2.0 - 2026-12-01

For SPT 4.1.6 (Escape from Tarkov 0.16.9.5) on AMD Radeon RX 9060 XT 16 GB, RX 9070 and RX 9070 XT. Install over 1.0.0; your settings are kept.

### New: shadows from lights

- Your flashlight and weapon light cast sharp ray-traced shadows of everything in the beam: props, door frames, walls. So do muzzle flashes, grenades, flashbangs, flares, other players' lights and nearby lamps that have a game shadow. Your own weapon never shadows your own light.
- The flashlight's dust cone keeps the game's own shadow, so it no longer shines through objects.
- New option "Shadows from all lamps": every lamp, fire and light in view casts ray-traced shadows, including the many the game draws without any shadow. It is on at the High and Max presets and costs about 0.5 to 1.5 ms.
- Lit surfaces keep the game's brightness. Only the shadows are added.
- New F12 rows in "2. Ray tracing": "Ray-traced flashlight shadows" and "Shadows from all lamps". More options are under "Show advanced".

### New: The Lab ceiling panels

- The ceiling light panels of The Lab cast soft ray-traced shadows under desks and behind pillars and containers, and no longer light up rooms through walls.
- New F12 row "Ceiling panel shadows (Labs)", and the advanced setting "Area-light shadow strength" (0 to 1) if you want the shadows lighter.
- Off on the Low preset.

### New: light shafts

- The glowing dust halos and light cones of the brightest lamps near you now stop at walls, shelves and floors instead of shining through them. Unblocked, they look exactly as before. Mostly visible at night.
- New F12 row "Ray-traced light shafts". The preset sets how many lamps get them: Low 0, Medium 4, High 8, Max 16.

### New: real character and weapon shapes

- Players, bots and bodies now block light with their real body, gear and weapon instead of simple capsules. Their shadows and contact shading are person-shaped.
- Your own weapon, arms and body are in the ray-traced scene too, for example contact shading at your feet when you look down.
- The preset sets how many of the nearest characters get real shapes: Low 0 (simple shapes), Medium 4, High 8, Max 12. Settings under "Show advanced", group "Ray tracing: characters and doors".

### New: rain

- Rain ripples in puddles and on wet floors now stay visible in ray-traced reflections instead of being smoothed away.
- As surfaces get wetter, more of them get ray-traced reflections. Wet surfaces that keep the game's own reflection now match the strength of the ray-traced ones.
- Characters no longer show up as simple shapes in mirror-like puddles.
- New advanced setting "Rain ripple detail" (0 to 1). Cost: well under 0.1 ms while it rains, nothing when it is dry.

### New: hideout

- Ray tracing now also works in your hideout: bounce light, corner shading, lamp light and flashlight shadows. It is never more than 20 % brighter than the game's own hideout lighting, and it follows the generator, upgrades and lighting levels. Reflections in the hideout stay the game's own.
- New F12 row "Ray tracing in the hideout". "Rebuild hideout scene" under "Show advanced" reads the hideout again if another mod adds objects.

### Better lighting

- Lamp light at night is smoother: a new light grid picks the lamps that matter most for each spot, so lamp-lit walls and ceilings show less crawling grain at the same brightness.
- Specular occlusion: the game's pale sky reflection is removed where the sky cannot be seen, such as under tables, shelves and overhangs and in covered rooms. Open areas are unchanged. No cost. Settings "Specular occlusion" and "Specular occlusion strength" under "Show advanced".

### Fixes

- Fixed a stutter every few seconds on every map and in the hideout, also with ray tracing switched off. The mod searched the whole scene for objects that were not there, about 45 ms each time. It now searches only a few times per raid.
- The documentation now says correctly that ray tracing is on after a new install. Frame generation is still off until you switch it on.

### Performance

- At the Medium preset, a night scene with lamps costs about 0.5 to 1 ms more than in 1.0.0. The busiest scenes (many lamps, several moving characters and rain at once) cost up to about 1.3 ms more. Daytime scenes cost about 0.1 to 0.3 ms more, mostly for the real character shapes.
- High and Max cost more because "Shadows from all lamps" is on there (about 1 to 1.3 ms at night).
- In The Lab, the ceiling panel shadows cost about 0.6 ms on the graphics card plus about 0.2 ms of waiting. Turn off "Ceiling panel shadows (Labs)" if you need the frames.
- New debug views 18 to 29 for the new features (Left Ctrl + F7).

## 1.0.0 - 2026-12-01

First public release, for SPT 4.1.6 (Escape from Tarkov 0.16.9.5) on AMD Radeon RX 9060 XT 16 GB, RX 9070 and RX 9070 XT.

### Ray tracing

- Ray-traced indirect light (global illumination) with 1 to 4 light bounces.
- Ray-traced ambient occlusion.
- Ray-traced sun shadows, combined with the game's own sun shadows.
- Ray-traced reflections on smooth surfaces. They replace the game's sky-only reflections and its screen-space reflections.
- Bounce light from the map's lamps, glowing surfaces, muzzle flashes, explosions, signal flares and flashlights.
- Glass, foliage, characters and moving doors in the ray-traced scene.
- Denoising by AMD FSR Ray Regeneration, with an optional reduced denoiser resolution.
- Brightness match that keeps the result close to the game's own lighting.
- Quality presets Low, Medium, High and Max, plus "Lighting" and "Ray tracing" rows in Settings > Graphics.
- On / off compare key (Left Ctrl + F6).

### Upscaling

- AMD FSR 4 in place of the game's FSR 3, with Native AA, Quality, Balanced, Performance and Ultra Performance modes.
- "AMD FSR 4" and "AMD FSR 4 sharpness" rows in Settings > Graphics.
- Separate modes for raids and for the hideout and menus.
- Choice of the AMD FSR 4.1.1 or 4.1.2 runtime, with automatic fallback.
- FSR 4 / FSR 3 compare key (Left Ctrl + F5).

### Frame generation and latency

- AMD FSR frame generation through a proxy swap chain, with optional async compute.
- Frame generation pauses in menus and the inventory, and optionally in magnified scopes.
- AMD Anti-Lag 2, with or without frame generation.
- "Frame generation" and "Anti-Lag 2" rows in Settings > Graphics.

### General

- Simple F12 menu with four groups. Every other setting is under "Show advanced".
- Overlay with frame rate, FSR 4 state, ray-tracing cost and video memory (Left Ctrl + F4).
- On-screen notices that say why a part is off and what to do.
- Graphics card check: on unsupported cards the mod switches itself off and the game runs unchanged.
