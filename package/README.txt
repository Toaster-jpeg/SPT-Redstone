SPT-Redstone 1.5.0
==================
A client mod for SPT 4.1.6 (Escape from Tarkov 0.16.9.5) on AMD Radeon RX 9000 cards:
  - Ray-traced lighting: indirect light, ambient occlusion, sun shadows, reflections,
    shadows from flashlights, lamps, explosions and fires, light shafts that stop at
    walls, sun shafts, light from glowing surfaces, The Lab's ceiling panel shadows,
    real character shapes, rain ripples, magnified scopes and the hideout.
    Denoised by AMD FSR Ray Regeneration.
  - Camera and light: SPT-Redstone's own camera (exposure, lens glow, colour), a
    lighting look (Game / Balanced / Realistic), sun and surface detail, and weather
    that looks like the sky.
  - AMD FSR 4 upscaling in place of the game's FSR 3, also inside magnified scopes.
  - AMD FSR frame generation and AMD Anti-Lag 2.

Requirements
------------
- AMD Radeon RX 9060 XT 16 GB, RX 9070 or RX 9070 XT. Other cards are not supported:
  the mod switches itself off and the game runs as normal.
- AMD Software: Adrenalin Edition 25.12.1 or newer.
- Windows 11. The game on DirectX 11 (the default).
- Microsoft Visual C++ 2015-2022 Redistributable (x64).
- Fika 2.4.6: install on each player's PC, not on the server or a headless client.
- Not together with another mod that replaces the game's FSR 3 pass or its lighting: the matching part of SPT-Redstone stays
  off while one is loaded (a notice names it).
- Ray tracing and FSR 4 are for the flat screen. In VR the game's own lighting and upscaling are used.

Install
-------
1. Close the game.
2. Extract the zip into your SPT folder (where EscapeFromTarkov.exe is) and overwrite.
3. Start the game. In Settings > Graphics, pick an "AMD FSR 4" mode.
4. Ray tracing starts on, at the Medium preset. Frame generation starts off: to use it,
   press F12 > SPT-Redstone, switch on "Frame generation" and restart the game.
Updating from 1.0.0 or 1.2.0: close the game, delete the folder BepInEx/plugins/SPT-Redstone/,
then extract the new zip as above. Your settings file is kept. Settings with new names move over
by themselves; "Infinite depth", "Reactive mask", "Detailed FSR log" and the full-resolution mode
in "Mode in raid" / "Mode in hideout and menus" start from their defaults. New settings start at
their defaults, and the new preset rows take your preset's values. FSR 4 now runs in the rt/
folder; the old fsr/ folder is no longer used.

Uninstall
---------
Delete:
  BepInEx/plugins/SPT-Redstone/
  BepInEx/patchers/RedstoneFG.Preloader.dll
  BepInEx/config/spt.redstone.cfg (optional: your settings)

Hotkeys
-------
  Left Ctrl + F4   overlay on / off
  Left Ctrl + F6   ray tracing on / off (compare with the game's lighting)
  Left Ctrl + F5   FSR 4 / game FSR 3 compare
Change them in F12.

Settings
--------
F12 > SPT-Redstone. Four groups: Upscaling (FSR 4), Ray tracing, Frame generation and
Anti-Lag, Overlay and notices. Tick "Show advanced" for everything else.
New since 1.2 in group Ray tracing: "Sun shafts", "Ray tracing in scopes", "Glowing
surfaces light the room", "Glow light strength", "Glowing surfaces in reflections",
"Weather look", "Camera stage", "Camera colour", "Lighting look" and "Sun and surface
detail". Under "Show advanced": more light sources (fires and candles lit during the
raid, vehicle lights, rocket hits, distant shooters, IR lights under night vision,
tracers), cloud shadows, material gloss in reflections, FSR 4 in scopes, character
motion for FSR, and the camera and light tuning rows ("RT: 10. Camera and light").
Most are on by default; each can be switched off in F12.
What changed: CHANGELOG.md on the project page (link below).
In Settings > Graphics: "AMD FSR 4", "AMD FSR 4 sharpness", "Lighting" (Off / Low /
Medium / High / Max), "Ray tracing", "Frame generation", "Anti-Lag 2".
Settings file: BepInEx/config/spt.redstone.cfg
Problems: see the on-screen notice and BepInEx/LogOutput.log.

Licence
-------
GNU General Public License, version 3 only (GPL-3.0): LICENSE.txt. SPT-Redstone is its own code; the AMD and Microsoft
runtime files it ships, and their licences, are listed in THIRD-PARTY-NOTICES.md.
Copyright (C) 2026 Toaster-jpeg.
Source and full documentation: https://github.com/Toaster-jpeg/SPT-Redstone
