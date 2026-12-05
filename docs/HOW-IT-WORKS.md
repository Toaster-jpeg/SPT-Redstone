# How SPT-Redstone works

This is a short technical overview. It is for people who want to read or change the source. Build steps are in [BUILDING.md](BUILDING.md).

## Pieces

| Piece | Language | Role |
|---|---|---|
| `SPT-Redstone.dll` | C# (BepInEx plugin, Harmony patches) | Settings, game hooks, scene collection, per-frame command buffers, Graphics menu rows, overlay and notices |
| `ToastRT.dll` | C++17, HLSL | Ray tracing: its own Direct3D 12 device, the ray-traced scene, compute shaders, AMD FSR Ray Regeneration; and the AMD FSR 4 upscaler |
| `RedstoneFG.dll` | C++17 | Frame generation through a proxy swap chain, and AMD Anti-Lag 2 |
| `RedstoneFG.Preloader.dll` | C# (BepInEx patcher) | Loads `RedstoneFG.dll` early, before Unity creates its swap chain |

The game (Escape from Tarkov on Unity 2022.3) renders with Direct3D 11. AMD FSR 4, FSR Ray Regeneration and FSR frame generation are Direct3D 12 libraries. So each native part creates its own Direct3D 12 device on the same graphics card as the game. It shares textures and fences with the game's Direct3D 11 device.

## Start-up

At game start the plugin checks the graphics card (an AMD Radeon RX 9000 series card, RDNA 4, by PCI ids or name; any video memory size: a new install starts ray tracing at Medium, or at Low on an 8 GB card). It also checks whether another mod patches the same game functions (see below). Then it starts two modules, FSR and RT, each with its own on / off switch and status.

When ray tracing is on, the plugin loads `ToastRT.dll` by full path. `ToastRT.dll` creates its Direct3D 12 device on the adapter Unity renders on, matched by adapter LUID. It goes through the DirectX Agility SDK device factory (SDK version 616, the `D3D12Core.dll` shipped in `rt/D3D12/`), with the system's Direct3D 12 as fallback. It requires DXR tier 1.1 and Shader Model 6.6. The compute pipelines are created once in the main menu. The shaders ship precompiled: they are compiled to signed DXIL at build time with DXC and embedded in the DLL.

AMD's FidelityFX loader takes its providers from its own folder. So `rt/` (Ray Regeneration and the FSR 4 upscaler) and `fg/` each hold their own copy of the loader, next to the AMD libraries that folder needs.

## Ray tracing

### Scene

When a raid loads, the plugin walks the map's renderers: static meshes, terrain, trees and bushes, glass, doors and fixtures. It filters out what does not belong in the rays (tiny props, decals, objects the game never draws). It hands vertex and index buffers to the native side in small slices per frame.

The native side builds one bottom-level acceleration structure (BLAS) per unique mesh, compacts it, and builds a top-level acceleration structure (TLAS) over all instances:

- Terrain is built from the height map at the "Terrain step" spacing, in tiles.
- Alpha-tested leaves and glass are non-opaque geometry.
- Very detailed objects can use a simpler level of detail.
- Each material gets a mean albedo, read from its texture on the GPU.

The build runs behind the loading screen. Its size is checked against the "Scene: memory budget" and the free video memory.

During the raid, the TLAS is updated for moving parts:

- Doors move with the game.
- Broken windows leave the scene.
- The nearest players, bots and bodies, and your own weapon, arms and body, are added with their real shapes. The plugin sends their meshes once and their bone matrices each frame. `ToastRT.dll` skins the meshes in a compute shader (Unity's linear blend skinning) and refits one BLAS per character. A body that stops moving is rebuilt once as a compact, static BLAS. Characters further away, and every character on the Low preset, are simple capsules and boxes that follow their bones.

The hideout is one scene in which every upgrade level is already present and only switched on and off. The plugin reads it once when you enter, with every level included, and then shows or hides each part from the game's own on / off state. In the hideout the brightness match is limited to 20 % above the game's own lit colour per pixel.

### Per frame

The plugin adds command buffers to the main camera at three points of Unity's deferred pipeline:

1. **Before lighting.** Depth and the G-buffer (albedo, specular and smoothness, normals) are copied into textures shared with the Direct3D 12 device. The game's Direct3D 11 context signals a shared fence.
2. **After the sun's screen-space shadow mask.** The ray-traced, denoised sun shadow is blended into the game's own sun shadow mask. That way it shades the game's sun lighting exactly where the game's shadow would.
3. **After lighting.** The lit frame is handed to the Direct3D 12 side. The composite adds the denoised indirect light, ambient occlusion and reflections, takes out the ray-traced shadows of the game's lights, and the result is copied back. The game then continues with its own post-processing, upscaling and HUD.
4. **In The Lab only: after the game's area-light panels.** The game draws its ceiling panels later than the composite. A fourth point, after the last panel pass, takes the shadowed part of the panels' light out of the frame.

Light shafts are added into the game's own half-resolution volumetric light buffer with the game's own blend shader, in place of the game's draw for those lamps.

On the Direct3D 12 side, the work runs as compute shaders that use DXR 1.1 inline ray tracing (`RayQuery` in compute shaders, Shader Model 6.6). There are no ray-tracing pipeline objects or shader tables. The kernels are:

- **Prepare:** linear depth, camera motion vectors from depth, normals, roughness and albedo guides for the denoiser.
- **Sun:** one shadow ray per pixel toward a cone around the sun direction (soft edges from the sun's angular size; the cone widens in haze and fog). With "Leaves in sun shadows" off (the default), whole trees are left out of these rays, because the game already draws their shadows with their leaves. Next to an object's ray-traced shadow, the game's soft shadow edge is replaced by the ray-traced edge ("Ray-traced shadow edges"). At "Sun shadow strength" 0 this kernel does not run.
- **Indirect light:** cosine-distributed rays, optionally a checkerboard of half the pixels. Each hit is shaded with:
  - the game's sun, with a shadow ray;
  - the game's sky light (its spherical-harmonics ambient);
  - the map's lamps and dynamic lights (muzzle flashes, explosions, flares, flashlights), picked by weighted reservoir sampling. With more than 8 lights, a world-space light grid, rebuilt each frame, keeps per cell an estimate of how much each light reaches it, so the sampling favours lamps that are not blocked.

  Further bounces follow when "Light bounces" is above 1. Ambient occlusion comes from the hit distances, or from extra short rays.
- **Reflections:** one or two rays per pixel on surfaces smoother than a cut-off. Rays that miss read the game's own reflection cubemap. In rain, the cut-off widens with wetness, and the fine ripple detail of the game's wet-surface normals, which the denoiser would smooth away, is put back from the per-pixel traced signal.
- **Light shadows:** the game's own lights (flashlights, muzzle flashes, lamps) stay the game's direct light. For up to 16 of them, a shadow ray per pixel finds the part of each light's contribution that is blocked. With "Shadows from all lamps", up to 64 more lamps share one or a few rays per pixel, picked by their contribution, and the result is filtered over time and space by its own filter. The game skips its own shadow maps for those lights.
- **Light shafts:** for the brightest lamps near you, a light-space visibility map is traced, and the game's own volumetric scattering march (same steps, phase function and dither) runs with that visibility term at half resolution.
- **Sun shafts:** a sun-visibility map around the camera is traced (only the cells that changed are traced again), and a march at half or quarter resolution scatters sunlight in the game's own fog with that visibility.
- **Glowing surfaces:** emissive surfaces without a lamp of their own become small area lights with a shadow test, up to a screen budget; reflection hits read their emission.
- **Area-light shadows (The Lab):** the same idea for the game's ceiling panels. Each pixel's panel light is computed with the game's own area-light lookup tables. SPT-Redstone ships no copy of them: the plugin reads them from the running game once per session and hands them to `ToastRT.dll` (`RtSetAreaLut`); if they cannot be read, only the panel shadows stay off. A ratio estimator with its own temporal and spatial filter gives the shadowed fraction.
- **Composite:** adds the indirect light times the surface albedo, applies ambient occlusion, takes out the light-shadow part, and fades out toward the maximum distance. It replaces the game's sky-only reflection term with the traced one. Where it keeps the game's reflection term (rough surfaces), specular occlusion scales it down where the denoised bounce light shows that the sky is hidden. A "game match" step keeps the result within a band around the game's own brightness for that pixel.

While ray tracing draws, the game's flat sky ambient is zeroed for the main camera only. A magnified scope gets a second ray-traced view with its own denoiser contexts (setting "Ray tracing in scopes"); other cameras keep the game's own lighting. The game's screen-space reflections are switched off while ray-traced reflections are on, and restored afterwards.

### Denoising

The noisy signals go to **AMD FSR Ray Regeneration** (FidelityFX denoiser, through AMD's ffx-api):

- One context denoises indirect diffuse light, ambient occlusion and the reflections (indirect specular).
- A second context denoises the sun's shadow (dominant light visibility).

The first context can run at a reduced resolution (75, 67 or 50 % per side). Its result is then upsampled with depth and normal weights. Contexts are created behind the loading screen, because a context created while video memory is full can end up in slower shared memory. A self-check rebuilds a context that suddenly turns slow.

### Synchronisation

Both devices signal one shared fence with one rising counter. Each side waits on the GPU for the other's last signal before it signals itself, so the fence never goes backwards. The CPU never blocks per frame. Resources are kept in a ring of a few frame slots.

The ray-tracing work runs on the Direct3D 12 device's own queue. The game's Direct3D 11 work waits only where it needs the result: at the sun mask and at the composite. If the Direct3D 12 device is lost or reports an error, ray tracing switches itself off for the session and the game's own lighting returns. FSR 4 keeps running (on its own device by default; on the shared device it moves to its own device by itself).

## Camera and light

These parts change how the lit frame becomes the final picture. Their settings are in the section "RT: 10. Camera and light".

- **Camera stage.** In raids, the game's camera effects (exposure, tone curve, bloom and colour filter) are replaced by SPT-Redstone's own. `ToastRT.dll` runs them as Direct3D 11 shaders on the game's own device and restores the game's graphics state afterwards.
  - The exposure is metered from a brightness histogram. It adapts with a fixed time constant, so the speed is the same at any frame rate. By day it may lift dark interiors a little above the game's limit; at night it never brightens.
  - The lens glow spreads light from bright sources without adding any.
  - The tone curve keeps the hue of bright colours. "Camera colour" Neutral adds a gentle white balance; Game applies the game's own colour filter instead.
  - A vignette and a fine dither (against colour bands) finish the picture.
  - Night vision, thermal vision, menus and the hideout keep the game's camera.
- **Lighting look.** The composite's brightness match (see "Composite" above) keeps the result inside a band around the game's own brightness. The look sets that band. Game is the narrow band of earlier versions. Balanced and Realistic allow deeper shade and more bounce colour, and add the bounce light in linear light. Three guards keep the picture readable: pixels of players and bots (from the game's own stencil mask) always use the Game band; where the game's own picture is dark, its fill light is kept; and in fog the band eases back toward Game.
- **Sun and surface detail.** The game's sun term is taken out of the lit colour and replaced by a physically based sun in linear light, using the G-buffer and the final sun shadow mask. Where the mask is 0 or a surface faces away from the sun, nothing changes, so shadows are never darkened. The same setting gives non-metals a minimum reflectance of 2 %, lets a low sun shine through thin leaves (with a ray from the leaf's sun side), and scales the sky reflection of rough surfaces by the ray-traced bounce light, so rough metal reflects its surroundings. Off, Half and Full scale all four.
- **Specular anti-aliasing.** Before the game lights the frame, a compute pass on the game's Direct3D 11 device softens the smoothness in the G-buffer where the normal detail is finer than a pixel, keeping the average brightness. Bumpy shiny surfaces then stop sparkling. The same pass fades highlights that would reflect the inside of the surface.
- **Reflections.** Traced reflections are weighted by the viewing angle and roughness (a split-sum term with multiple-scattering compensation). Each reflection hit gets the game's own height fog over the reflected distance, coloured from the sky in that direction.
- **Weather.** On most maps the game's visible fog stays at its clear-weather value whatever the weather says. With "Weather look" on Follow weather, the fog density follows the raid's weather, plus a little haze in rain and snow, capped at about 150 m of visibility. On partly cloudy days the sun keeps its full strength between the clouds; the cloud shadows still darken it. Sun shafts and reflection fog read the same fog density. Only your own picture changes.

## FSR 4 upscaling

A Harmony prefix replaces the game's FSR 3 upscale pass. Each frame, the game's depth and motion vectors are copied into textures shared with `ToastRT.dll`, together with the camera jitter. The colour is read from the game's own copy of the frame (setting "Use the game colour buffer"; off = one more copy). `ToastRT.dll` runs the AMD FSR 4 upscaler on a Direct3D 12 device (its own by default, or the ray-tracing device: F12 "FSR device") and copies the result back into the game's Direct3D 11 frame. When ray tracing is off, `ToastRT.dll` is loaded for FSR 4 alone. The FSR context for the next scene is created behind the main menu or a loading screen, not in the first frame. If the driver has no FSR 4, the same path runs FSR 3.1. If FSR 4 cannot run (or stops with an error), the game's own upscaling is used for the session. If another mod also replaces the game's FSR 3 pass, the FSR 4 part steps aside for the session and a notice names that mod. In VR (a stereo camera) the game's own upscaling is used.

The Graphics menu's "FSR 3.0" row is reused for AMD FSR 4. It stays bound to the game's own FSR 3 setting, so the game's settings file stays valid without the mod. The plugin also tells the game "FSR 3 is upscaling" when the game asks, so the game uses the same texture mip bias as with its own FSR 3.

## Frame generation

Frame generation must own the swap chain from the start, and Unity creates its swap chain very early. So frame generation is split in two:

1. **`RedstoneFG.Preloader.dll`** is a BepInEx preloader patcher. BepInEx runs patchers during Mono start-up, before Unity creates its Direct3D 11 device and swap chain. The patcher reads `spt.redstone.cfg` as text. If frame generation and FSR 4 are on, it loads `fg/RedstoneFG.dll` and calls its install function. It skips headless starts (`-batchmode`, `-nographics`). When frame generation is off, nothing is loaded and the game starts as without the mod.
2. **`RedstoneFG.dll`** first checks the graphics card with the same rule as the plugin (an AMD Radeon RX 9000 series card, by PCI ids or name; since 1.5.3 the preloader always passes the flag that skips its older 16 GB video memory rule). On any other card it installs nothing and the game's own swap chain is used. It checks again on the adapter of the game's Direct3D 11 device when the swap chain is created. It then hooks DXGI's swap chain creation (`CreateSwapChain` and `CreateSwapChainForHwnd`). When the game creates its Direct3D 11 swap chain, it hands back a **proxy swap chain** instead. Behind it is RedstoneFG's own Direct3D 12 device and AMD's frame generation swap chain.

Each Present:

- The game renders into a back buffer shared with the Direct3D 12 device.
- RedstoneFG copies it, plus the render-size depth and motion vectors that the FSR 4 path already prepared, into its own textures.
- RedstoneFG configures and prepares AMD FSR frame generation.
- AMD's swap chain generates the in-between frame and paces real and generated frames.

With "Async compute" on, AMD's frame generation workload runs on a compute queue next to the game's work. Frame generation pauses in menus and the inventory, and optionally in magnified scopes. With no FSR 4 frame (loading screens, FSR off), a Present goes out without generation.

## Anti-Lag 2

AMD Anti-Lag 2 needs one call per frame just before the game reads input. The plugin inserts that call at the start of Unity's `EarlyUpdate`, where input is polled. On the game's Direct3D 11 device it uses AMD's driver extension, and needs no hook or proxy. When frame generation is active, the same call also marks frames on the Direct3D 12 presentation device, so AMD's swap chain can tell real frames from generated ones. Anti-Lag 2 works without frame generation: the plugin then loads `RedstoneFG.dll` only for its Anti-Lag 2 functions.

## Failure handling

Every part fails closed:

- A missing file, an unsupported card or driver, a failed device or a C# exception turns that part off for the session.
- The game's own rendering is restored.
- One notice is shown, and the detail is written to `BepInEx/LogOutput.log`.
- The other parts keep running.

