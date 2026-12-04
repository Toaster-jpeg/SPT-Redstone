// RtDirect.cs - ray-traced shadows for the game's own direct light of point and spot lights, in two tiers. The game keeps drawing
// every light; this file only decides which lights get a ray-traced shadow and sends their rows (it is the one owner of light
// shadows).
//
// Exact tier (at most 16 rows, RT_LIGHTF_DIRECT, count in reserved0.w), one shadow ray per pixel and light:
//   1. the FPS camera's OnPreCull switches the game's own shadow of a picked light off for this camera only:
//      shadowStrength = saved x (1 - w), and once w = 1 also shadows = None (no shadow map is rendered for it); OnPostRender
//      puts back exactly what the game had (CullingLightObject writes these in Update only, never during a camera render).
//      Lights without a game shadow (shadows None: muzzle flashes, most pool lights) are not touched at all;
//   2. the native composite takes the ray-traced shadowed part of that light's direct term out: colour -= w x (1 - V) x B.
//   Admission, in this order: your own lights (pinned); short flashes inside the view (others' muzzle flashes, grenade /
//   flashbang / bursting-lamp pool lights, explosion flashes of particle Lights modules rebuilt by RtSrcParticleLights);
//   moving lights (others' flashlights, flares, rotating alarm lamps with a game shadow); still lamps that have a game shadow;
//   fires, candles and flickering lamps without a game shadow ("Fire shadows"). Inside a tier by score
//   lum(C x I) x range² / max(d, 1)². Flashes are admitted while their summed estimated screen coverage stays within
//   "Light shadows: flash budget"; every other light but your own while it stays within "Light shadows: screen budget"
//   (screens). "Shadowed lights per frame" caps the steady rows; flashes may add FlashExtraRows rows on top (at most 16). A
//   light picked last frame counts 25 % more score and 25 % less coverage (no flicker at the edges). Coverage = the share of
//   the screen the light's range sphere covers x the cone share of a spot; with the camera inside the range: 1 for a point
//   light, the cone's share of the view's solid angle for a spot.
//   Particle lights have no Unity Light: they take a synthetic slot (position, colour, intensity, range of this frame), weight
//   w = admission x "Explosion shadow safety" x the module's light share, end bias 0.5 m (the light sits at the impact point)
//   and a 0.3 m emitter for a soft fireball edge.
//   w fades 0 -> 1 when a light is picked and back when it is dropped ("Light shadows: fade (s)"); with shadowStrength = 1 - w
//   the blend from the game's shadow to ours is linear. Flashes switch at once (w = 1 on the frame they are admitted, 0 after):
//   the composite keeps no history, so a 1-frame flash gets exactly 1 frame of shadow.
// Stochastic tier ("Shadows from all lamps", at most 64 rows, RT_LIGHTF_DIRECT_MANY, count in lights.w bits 8..15): the still
//   lamps the exact tier does not take. Each pixel traces a few rays among them and a filter on the native side denoises the
//   shadow fraction. Nothing on the Unity side changes: the row weight w = (1 - s) x fade, with s = the game's own shadow
//   strength (0 when its shadows are None), blends our shadow linearly with the game's map. Lamps are picked by
//   lum(C x I) x range² / max(d, 1)² x (1 - s) with a 50 % stay bonus and fade in / out over 0.3 s. Left out: moving lamps,
//   cookies (until a cookie atlas exists), infrared, culling masks without every world layer, lamps outside the view.
// Volumetric beams (the game's VolumetricLight dust cone): the beam reads the light's shadows / shadowStrength in
//   VolumetricLight.SetupSpotLight (FPS camera OnPreRender) and is drawn unshadowed when shadows = None. So for a SPOT light with
//   an active VolumetricLight and a game shadow taken over by the exact tier, shadows stay as the game had them and the strength
//   is max(saved x (1 - w), min(saved, 0.001)): Unity keeps rendering the shadow map, and a postfix on SetupSpotLight (FPS
//   renderer only, not IsOptic) gives the beam's material the saved game strength back, so the beam is shadowed exactly as without
//   ray tracing. With strength eps the game's light term is 1 - eps x (1 - S) instead of 1, so after our subtraction a pixel is at
//   most eps x B darker than the exact cross-fade: at most 0.1 % of a full game shadow. That light's shadow map keeps its cost.
//   POINT lights with an active VolumetricLight and a game shadow are left out of the exact tier: their beam reads Unity's
//   built-in _LightShadowData, which cannot be given back to the beam alone. The stochastic tier changes no Unity value, so beams
//   of its lamps stay exactly the game's.
// Scopes (another camera) keep the game's shadows. With a ToastRT.dll that does not announce "direct-shadows-many", only the
// 1.1 sources (flashlights) are used and the stochastic tier stays off.
// Left out for good: infrared lights (the game zeroes pure-red lights unless night vision is on), lights with a culling mask of 0,
// lights that are off or at intensity 0, lights that are neither spot nor point.
// Pure functions (admission, coverage, fade, the game-shadow values, the rows, the row budget, lights.w) are separate from the
// Unity layer: test/DirectTest.cs. No allocation per frame; main thread: about 5 property reads per candidate light.
using System;
using System.Diagnostics;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace ToastRT
{
    internal static class RtDirect
    {
        internal const uint LightfDirect = 0x1000u;       // RT_LIGHTF_DIRECT (ToastRT.h, Lights.hlsli)
        internal const uint LightfDirectMany = 0x2000u;   // RT_LIGHTF_DIRECT_MANY
        internal const int NativeMax = 16;                // RT_DIRECT_MAX
        internal const int ManyMax = 64;                  // RT_DIRECT_MANY_MAX
        internal const int MaxTracked = 48;               // exact-tier candidates kept per frame (and while fading)
        internal const int MaxCand = 96;                  // lamp candidates read per frame
        internal const int ManySlots = 96;                // stochastic lamps kept (picked or fading out)
        internal const float StayBonus = 1.25f;           // exact tier: a picked light stays until another scores 25 % more
        internal const float ManyStay = 1.5f;             // stochastic tier: the same, 50 %
        internal const float ManyFadeSeconds = 0.3f;
        internal const float FlashRecent = 0.25f;         // s after a shot a weapon's muzzle light is looked at (the flash lasts 0.06 s)
        internal const float OwnScore = 1.0e6f;           // Score(own = true): own lights first
        internal const float BeamEpsilon = 0.001f;        // minimum game shadow strength of a light whose volumetric beam keeps the game's shadow
        internal const int TierOwn = 0, TierFlash = 1, TierMoving = 2, TierLamp = 3, TierFire = 4;
        internal const int SrcTactical = 0, SrcMuzzle = 1, SrcPool = 2, SrcFlare = 3, SrcLamp = 4, SrcParticle = 5;
        internal const int FlashExtraRows = 4;            // flashes may use this many rows above "Shadowed lights per frame" (at most NativeMax)
        internal const int MaxFireCand = 8;               // fires considered per frame (the strongest by score)

        internal static ConfigEntry<bool> Enabled, AllLamps, Others, OwnMuzzle, KeepGameMaps, Particle, Fires;
        internal static ConfigEntry<int> PerFrame, ManyRows, ManyRays, ManyHistory;
        internal static ConfigEntry<float> Budget, FadeSeconds, EndBiasOthers, EmitterRadius, FlashBudget, ParticleSafety;

        private static int _order;
        private static ConfigDescription D(string text, AcceptableValueBase range = null) =>
            new ConfigDescription(text, range, new Redstone.ConfigurationManagerAttributes { Order = _order-- });

        /// <summary>Section "RT: 6. Lamps" (RtConfig.Bind, before the presets: several rows are preset rows).</summary>
        internal static void Bind(ConfigFile c)
        {
            _order = 560;
            string s = RtLampsConfig.S6;
            Enabled = c.Bind(s, "Ray-traced flashlight shadows", true, D(
                "Your flashlight and weapon light cast real shadows of everything in the beam (props, door frames, walls) instead of the " +
                "game's soft or missing ones; so do muzzle flashes, grenades, flashbangs, flares, other players' lights and the lamps " +
                "near you that have a game shadow, as far as the screen budget below allows. Lit surfaces keep the game's brightness. " +
                "Off on the Low preset. Small cost."));
            AllLamps = c.Bind(s, "Shadows from all lamps", false, D(
                "Every lamp, fire and light in view casts ray-traced shadows (under tables, from door frames, of players), also the " +
                "many the game draws without any shadow. Lit surfaces keep the game's brightness. On at the High and Max presets; " +
                "costs about 0.5-1.5 ms."));
            PerFrame = c.Bind(s, "Shadowed lights per frame", 4, D(
                "How many lights get exact ray-traced shadows at a time (your own lights first, then flashes, moving lights and lamps " +
                "with a game shadow). 0 = none. Set by the Quality preset: Low 0, Medium 4, High 8, Max 16.", new AcceptableValueRange<int>(0, 16)));
            Budget = c.Bind(s, "Light shadows: screen budget", 1f, D(
                "How much of the screen the exact light shadows may cover in total, in screens (the cost grows with it). Your own " +
                "lights always count. Set by the Quality preset: Low 0, Medium 1, High 2, Max 4.", new AcceptableValueRange<float>(0f, 8f)));
            ManyRows = c.Bind(s, "Shadows from all lamps: lamps at most", 32, D(
                "How many lamps in view take part in \"Shadows from all lamps\" (the strongest and nearest first). Set by the Quality " +
                "preset: Low 16, Medium 32, High 32, Max 64.", new AcceptableValueRange<int>(0, 64)));
            ManyRays = c.Bind(s, "Shadows from all lamps: rays per pixel", 1, D(
                "Shadow rays per pixel for \"Shadows from all lamps\": more = less grain where several lamps overlap, more cost. " +
                "Set by the Quality preset: 1, Max 2.", new AcceptableValueRange<int>(1, 3)));
            ManyHistory = c.Bind(s, "Shadows from all lamps: history (frames)", 16, D(
                "How many frames the lamp shadows are averaged over: more = smoother, slower to follow a change. Leave as is.",
                new AcceptableValueRange<int>(2, 64)));
            Others = c.Bind(s, "Light shadows: lights of other players", true, D(
                "Also give other players' and bots' flashlights and muzzle flashes ray-traced shadows (within the budget above)."));
            OwnMuzzle = c.Bind(s, "Light shadows: own muzzle flash", false, D(
                "Your own muzzle flash also casts ray-traced shadows. Off by default: the flash is next to your eye, so its shadows are " +
                "mostly hidden, and automatic fire adds the cost on every flash frame."));
            FadeSeconds = c.Bind(s, "Light shadows: fade (s)", 0.25f, D(
                "How long a light takes to change from the game's shadow to the ray-traced one and back.", new AcceptableValueRange<float>(0f, 2f)));
            KeepGameMaps = c.Bind(s, "Light shadows: keep game shadow maps", false, D(
                "Troubleshooting: on = the game still renders its own shadow for these lights, only made invisible (costs as much " +
                "as without ray tracing). Off = the game skips it. Leave off."));
            EndBiasOthers = c.Bind(s, "Light shadows: gap at held lights (m)", 0.3f, D(
                "The shadow ray stops this far before a light held by another living player or bot, so its own body does not black it out. A dead bot's light gets no gap: the body lying on it shadows it.",
                new AcceptableValueRange<float>(0f, 1f)));
            EmitterRadius = c.Bind(s, "Light shadows: soft edge (m)", 0f, D(
                "Size of the light for the shadow edge: 0 = sharp shadows (no grain); larger = softer edges with some grain.",
                new AcceptableValueRange<float>(0f, 0.2f)));
            FlashBudget = c.Bind(s, "Light shadows: flash budget", 1f, D(
                "Screen budget of short flashes (muzzle flashes, grenades, flashbangs, mines), in screens, kept apart from the budget " +
                "above so a flash still casts its shadow while your flashlight is on. Flashes last well under 2 s, so their cost is a " +
                "short spike. Set by the Quality preset: Low 0, Medium 1, High 2, Max 2.", new AcceptableValueRange<float>(0f, 8f)));
            Particle = c.Bind(s, "Explosion light shadows", true, D(
                "The flash of modern grenades, mines, artillery and launcher rounds casts ray-traced shadows, so it no longer lights " +
                "the far side of a wall. Uses the flash budget above."));
            ParticleSafety = c.Bind(s, "Explosion shadow safety", 0.9f, D(
                "How much of an explosion flash's light its ray-traced shadow takes out (1 = all of it). Slightly below 1 so a shadow " +
                "is never darker than the room without the flash; lower it if shadowed areas look darker than before the flash.",
                new AcceptableValueRange<float>(0.5f, 1f)));
            Fires = c.Bind(s, "Fire shadows", true, D(
                "Fires, candles and flickering lamps that the game draws without a shadow get ray-traced shadows with whatever is " +
                "left of the screen budget, so firelight no longer shines through walls and tents. Set by the Quality preset: off at " +
                "Low, on from Medium."));
        }

        /// <summary>Explosion particle lights are wanted (the EmitGrenade postfix then hands their systems to RtSrcParticleLights).</summary>
        internal static bool WantsParticles => WantsSources && Particle != null && Particle.Value;

        // ============================================================================================ pure functions (tests)
        /// <summary>Score of a candidate: brightness x reach / distance^2 (0 = never picked); OwnScore added for own lights.</summary>
        internal static float Score(bool own, float lumColorIntensity, float range, float distance)
        {
            if (!(lumColorIntensity > 0f) || !(range > 0f)) return 0f;
            float d = Mathf.Max(distance, 1f);
            float s = lumColorIntensity * range * range / (d * d);
            return own ? OwnScore + s : s;
        }

        /// <summary>The exact tier's admission of n candidates. Order: tier (own, flash, moving, lamp), inside a tier by score; a
        /// light picked last frame counts StayBonus x its score and its coverage / StayBonus. Own lights are admitted whatever the
        /// budget; every other light only while the summed coverage stays within `budget` (a light that does not fit is skipped, a
        /// smaller one after it may still fit). At most maxRows. picked[] is in/out (last frame's picks in, this frame's out).
        /// Returns the count; used = the coverage admitted (undiscounted).</summary>
        internal static int AdmitCore(int[] tier, float[] score, float[] cover, bool[] picked, int n, int maxRows, float budget, out float used)
        {
            used = 0f;
            float test = 0f;
            int got = 0;
            for (int i = 0; i < n; i++)
            {
                _eff[i] = score[i] > 0f ? score[i] * (picked[i] ? StayBonus : 1f) : 0f;
                _cov[i] = Mathf.Max(cover[i], 0f) / (picked[i] ? StayBonus : 1f);
                _done[i] = false; picked[i] = false;
            }
            while (got < maxRows)
            {
                int best = -1;
                for (int i = 0; i < n; i++)
                    if (!_done[i] && _eff[i] > 0f && (best < 0 || tier[i] < tier[best] || (tier[i] == tier[best] && _eff[i] > _eff[best]))) best = i;
                if (best < 0) break;
                _done[best] = true;
                if (tier[best] != TierOwn && test + _cov[best] > budget + 1e-5f) continue;
                picked[best] = true; got++;
                test += _cov[best]; used += Mathf.Max(cover[best], 0f);
            }
            return got;
        }
        private static readonly float[] _eff = new float[MaxTracked], _cov = new float[MaxTracked];
        private static readonly bool[] _done = new bool[MaxTracked];

        /// <summary>Row cap of a frame with flashes: the steady cap + FlashExtraRows, at most NativeMax; 0 when the steady cap is 0.</summary>
        internal static int FlashRowCap(int maxRows) => maxRows <= 0 ? 0 : Mathf.Min(NativeMax, maxRows + FlashExtraRows);

        /// <summary>The exact tier's admission with a separate flash budget. Same order, stay bonus and skip-if-it-does-not-fit
        /// rule as AdmitCore, but flash-tier lights (TierFlash) are measured against flashBudget only, and every other light
        /// against budget only (own lights always fit). Steady lights (own, moving, lamps, fires) take at most maxRows rows;
        /// flashes add rows up to FlashRowCap(maxRows) in total. used / usedFlash = the coverage admitted (undiscounted) of each.</summary>
        internal static int AdmitSplit(int[] tier, float[] score, float[] cover, bool[] picked, int n, int maxRows, float budget, float flashBudget,
                                       out float used, out float usedFlash)
        {
            used = 0f; usedFlash = 0f;
            float test = 0f, testF = 0f;
            int got = 0, steady = 0, cap = FlashRowCap(maxRows);
            for (int i = 0; i < n; i++)
            {
                _eff[i] = score[i] > 0f ? score[i] * (picked[i] ? StayBonus : 1f) : 0f;
                _cov[i] = Mathf.Max(cover[i], 0f) / (picked[i] ? StayBonus : 1f);
                _done[i] = false; picked[i] = false;
            }
            while (got < cap)
            {
                int best = -1;
                for (int i = 0; i < n; i++)
                    if (!_done[i] && _eff[i] > 0f && (best < 0 || tier[i] < tier[best] || (tier[i] == tier[best] && _eff[i] > _eff[best]))) best = i;
                if (best < 0) break;
                _done[best] = true;
                if (tier[best] == TierFlash)
                {
                    if (testF + _cov[best] > flashBudget + 1e-5f) continue;
                    testF += _cov[best]; usedFlash += Mathf.Max(cover[best], 0f);
                }
                else
                {
                    if (steady >= maxRows) continue;
                    if (tier[best] != TierOwn && test + _cov[best] > budget + 1e-5f) continue;
                    steady++;
                    test += _cov[best]; used += Mathf.Max(cover[best], 0f);
                }
                picked[best] = true; got++;
            }
            return got;
        }

        /// <summary>The stochastic tier's pick: up to cap of n candidates by score, last frame's picks at ManyStay x their score.
        /// sel[] is in/out. Returns the count.</summary>
        internal static int ManyPickCore(float[] score, bool[] sel, int n, int cap)
        {
            for (int i = 0; i < n; i++) { _meff[i] = score[i] > 0f ? score[i] * (sel[i] ? ManyStay : 1f) : 0f; sel[i] = false; }
            int got = 0;
            for (int r = 0; r < cap; r++)
            {
                int best = -1;
                for (int i = 0; i < n; i++) if (!sel[i] && _meff[i] > 0f && (best < 0 || _meff[i] > _meff[best])) best = i;
                if (best < 0) break;
                sel[best] = true; got++;
            }
            return got;
        }
        private static readonly float[] _meff = new float[ManySlots];

        /// <summary>One fade step of the weight toward 1 (picked) or 0.</summary>
        internal static float FadeStep(float w, bool picked, float dt, float seconds)
        {
            if (!(seconds > 0f)) return picked ? 1f : 0f;
            float s = Mathf.Max(dt, 0f) / seconds;
            return Mathf.Clamp01(picked ? w + s : w - s);
        }

        /// <summary>The game's shadow settings for a light at weight w (saved = what the game had this frame). beam = a spot light
        /// whose active VolumetricLight must keep the game's shadow map: shadows stay and the strength never drops below
        /// min(saved, BeamEpsilon), so Unity still renders the map (a light the game left at strength 0 stays at 0).</summary>
        internal static void GameShadow(float w, float savedStrength, LightShadows savedShadows, bool keepMaps, bool beam, out float strength, out LightShadows shadows)
        {
            w = Mathf.Clamp01(w);
            strength = savedStrength * (1f - w);
            if (beam && savedShadows != LightShadows.None)
            {
                strength = Mathf.Max(strength, Mathf.Min(savedStrength, BeamEpsilon));
                shadows = savedShadows;
                return;
            }
            shadows = w >= 1f && !keepMaps ? LightShadows.None : savedShadows;
        }

        /// <summary>Whether the beam postfix gives the volumetric material the saved game strength back: only for the FPS camera's
        /// renderer (scopes keep what the light has), only while our shadow holds the light, only for a beam light, and only when
        /// SetupSpotLight took its shadowed path (shadows != None; otherwise the material's strength is unused).</summary>
        internal static bool BeamRestore(bool isOptic, bool applied, bool beam, LightShadows shadows) =>
            !isOptic && applied && beam && shadows != LightShadows.None;

        /// <summary>The beam postfix on a material (the offline test passes a fake one). Returns true when the strength was set.</summary>
        internal static bool BeamPostfixCore<TM>(TM material, bool isOptic, bool applied, bool beam, LightShadows shadows, float savedStrength,
                                                 Action<TM, float> setStrength)
        {
            if (material == null || !BeamRestore(isOptic, applied, beam, shadows)) return false;
            setStrength(material, savedStrength);
            return true;
        }

        /// <summary>POINT lights with an active VolumetricLight and a game shadow are left to the game (their beam reads Unity's
        /// built-in _LightShadowData, which follows the light's strength and cannot be restored for the beam alone).</summary>
        internal static bool SkipPointBeam(bool point, bool volumetricActive, LightShadows shadows) =>
            point && volumetricActive && shadows != LightShadows.None;

        /// <summary>The game's own shadow strength s of a light: its shadowStrength while it renders a shadow, else 0.</summary>
        internal static float GameStrength(LightShadows shadows, float shadowStrength) =>
            shadows != LightShadows.None ? Mathf.Clamp01(shadowStrength) : 0f;

        /// <summary>Weight of a stochastic row: w = (1 - s) x fade (the game's map keeps its share s).</summary>
        internal static float ManyWeight(float gameStrength, float fade) => Mathf.Clamp01(1f - gameStrength) * Mathf.Clamp01(fade);

        /// <summary>The game zeroes pure-red lights unless night vision is on (Internal-DeferredShadingEFT): never ours.</summary>
        internal static bool IsIr(Color c) => c.g <= 0f && c.b <= 0f;

        /// <summary>The light lights every world layer of the ray-traced scene (else B would be taken out where the game did not
        /// light at all).</summary>
        internal static bool WorldMaskOk(int cullingMask, int worldMask) => (cullingMask & worldMask) == worldMask;

        /// <summary>Does a sphere touch the frustum (planes pointing inwards, as GeometryUtility.CalculateFrustumPlanes)?</summary>
        internal static bool SphereInFrustum(Plane[] planes, Vector3 c, float r)
        {
            if (planes == null) return true;
            for (int i = 0; i < planes.Length; i++)
                if (Vector3.Dot(planes[i].normal, c) + planes[i].distance < -r) return false;
            return true;
        }

        /// <summary>Solid angle of a view frustum with half-angle tangents tanX, tanY (sr).</summary>
        internal static float ViewSolidAngle(float tanX, float tanY)
        {
            float sx = tanX / Mathf.Sqrt(1f + tanX * tanX), sy = tanY / Mathf.Sqrt(1f + tanY * tanY);
            return 4f * Mathf.Asin(Mathf.Clamp(sx * sy, 0f, 1f));
        }

        /// <summary>Share of a range sphere's outline a spot cone covers seen from outside: the cone's side view (a triangle of
        /// slant length r) plus its cap, relative to the sphere's disc. 0.5 at a 180-degree spot, 1 at 360.</summary>
        internal static float ConeShare(float cosOuter)
        {
            float c = Mathf.Clamp(cosOuter, -1f, 1f), s = Mathf.Sqrt(Mathf.Max(0f, 1f - c * c));
            return Mathf.Clamp01(0.5f * (1f - c) + s * c / Mathf.PI);
        }

        /// <summary>Estimated share of the screen (0..1) a light covers. toLight = light position - camera position; tanX / tanY =
        /// the view's half-angle tangents. Camera inside the range: 1 for a point light, the cone's share of the view's solid angle
        /// for a spot. Else the range sphere's projected disc over the screen, x ConeShare for a spot. The frustum test is separate
        /// (SphereInFrustum).</summary>
        internal static float Coverage(Vector3 toLight, float range, bool spot, float cosOuter, float tanX, float tanY)
        {
            if (!(range > 0f) || !(tanX > 0f) || !(tanY > 0f)) return 0f;
            float d2 = toLight.sqrMagnitude, r2 = range * range;
            if (d2 <= r2)
            {
                if (!spot) return 1f;
                float cone = 2f * Mathf.PI * (1f - Mathf.Clamp(cosOuter, -1f, 1f));
                return Mathf.Clamp01(cone / Mathf.Max(ViewSolidAngle(tanX, tanY), 1e-4f));
            }
            float rho2 = r2 / (d2 - r2);   // tan² of the sphere's angular radius
            float share = Mathf.PI * rho2 / (4f * tanX * tanY);
            if (spot) share *= ConeShare(cosOuter);
            return Mathf.Clamp01(share);
        }

        /// <summary>The 256-row budget of one light buffer slot without area records (see RowBudget).</summary>
        internal static void ClampRows(int lampRows, int hintRows, int exact, int many, out int exactOut, out int manyOut)
        {
            int a;
            RowBudget(lampRows, hintRows, exact, 0, many, out exactOut, out a, out manyOut);
        }

        /// <summary>The 256-row budget of one light buffer slot. Priority: lamp rows x
        /// (bounce) > hint rows > exact rows > area records (2 rows each) > stochastic rows; each block gets what is left after
        /// the blocks above it, so the lowest priority is trimmed first. The submit order stays lamps, hints, exact, stochastic,
        /// area. areaRecords / areaOut count records, not rows. Pure (test/AreaTest.cs, test/DirectTest.cs).</summary>
        internal static void RowBudget(int lampRows, int hintRows, int exact, int areaRecords, int many, out int exactOut, out int areaOut, out int manyOut)
        {
            int avail = Mathf.Max(0, RtNative.MaxLights - Mathf.Max(lampRows, 0) - Mathf.Max(hintRows, 0));
            exactOut = Mathf.Clamp(exact, 0, Mathf.Min(NativeMax, avail));
            areaOut = Mathf.Clamp(areaRecords, 0, Mathf.Min(RtAreaShadows.NativeMax, (avail - exactOut) / 2));
            manyOut = Mathf.Clamp(many, 0, Mathf.Min(ManyMax, avail - exactOut - 2 * areaOut));
        }

        /// <summary>RtFrameConstants.lights.w: bits 0..7 kept (debug view 13), bits 8..15 stochastic rows, 16..19 rays per pixel
        /// (1..3), 20..27 history cap (2..64; 0 = the native default 16), bit 28 checkerboard (each pixel traces every other frame;
        /// follows "Checkerboard GI", i.e. the Low and Medium presets). No stochastic row = every tier bit 0 (off).</summary>
        internal const uint LightsWCheckerboard = 0x10000000u;   // RT_LIGHTS_W_MANY_CB
        internal static uint LightsW(uint w0, int manyRows, int rays, int history, bool checkerboard = false)
        {
            uint w = w0 & 0xFFu;
            if (manyRows <= 0) return w;
            uint h = history <= 0 ? 0u : (uint)Mathf.Clamp(history, 2, 64);
            return w | ((uint)Mathf.Min(manyRows, ManyMax) << 8) | ((uint)Mathf.Clamp(rays, 1, 3) << 16) | (h << 20)
                     | (checkerboard ? LightsWCheckerboard : 0u);
        }

        /// <summary>An exact (DIRECT) row: the light as the game's light pass sees it (gamma project: colour x intensity as is).</summary>
        internal static RtLightDesc Row(Vector3 pos, Vector3 forward, Vector3 right, bool spot, float range, float spotAngle, Color color,
                                        float intensity, float w, float endBias, float emitterRadius)
        {
            var d = new RtLightDesc
            {
                px = pos.x, py = pos.y, pz = pos.z, range = range,
                r = color.r * intensity, g = color.g * intensity, b = color.b * intensity,
                typeFlags = (spot ? RtNative.LightSpot : RtNative.LightPoint) | RtNative.LightfShadow | LightfDirect,
                dx = forward.x, dy = forward.y, dz = forward.z,
                cosOuter = spot ? Mathf.Cos(0.5f * spotAngle * Mathf.Deg2Rad) : -1f,
                cosInner = -1f,
                sizeA = Mathf.Max(emitterRadius, 0f), sizeB = 0f,
                tangentOct = spot ? PackOct(right) : 0u,
                boxX = Mathf.Max(endBias, 0f), boxY = Mathf.Clamp01(w), hardness = 0f, cookie = 0u,
            };
            return d;
        }

        /// <summary>A stochastic (DIRECT_MANY) row: the same fields as an exact row; boxY = w = (1 - s) x fade, cookie = the light's
        /// stable id (never 0), end bias 0 = the native default.</summary>
        internal static RtLightDesc ManyRow(Vector3 pos, Vector3 forward, uint rightOct, bool spot, float range, float cosOuter, Color color,
                                            float intensity, float w, float emitterRadius, uint id)
        {
            return new RtLightDesc
            {
                px = pos.x, py = pos.y, pz = pos.z, range = range,
                r = color.r * intensity, g = color.g * intensity, b = color.b * intensity,
                typeFlags = (spot ? RtNative.LightSpot : RtNative.LightPoint) | RtNative.LightfShadow | LightfDirectMany,
                dx = spot ? forward.x : 0f, dy = spot ? forward.y : 0f, dz = spot ? forward.z : 0f,
                cosOuter = spot ? cosOuter : -1f, cosInner = -1f,
                sizeA = Mathf.Max(emitterRadius, 0f), sizeB = 0f,
                tangentOct = spot ? rightOct : 0u,
                boxX = 0f, boxY = Mathf.Clamp01(w), hardness = 0f, cookie = id == 0u ? 1u : id,
            };
        }

        /// <summary>The stable id of lamp `index` (RtLamps.Emit uses the same): index + 1, never 0.</summary>
        internal static uint LampId(int index) => ((uint)(index + 1) & 0x7FFFFFFFu) == 0u ? 1u : (uint)(index + 1) & 0x7FFFFFFFu;

        /// <summary>RtPackSnorm16x2(RtOctEncodeSigned(v)): low 16 bits = x (Bindings.hlsli RtUnpackTriNormal).</summary>
        internal static uint PackOct(Vector3 v)
        {
            float s = Mathf.Abs(v.x) + Mathf.Abs(v.y) + Mathf.Abs(v.z);
            if (!(s > 0f)) return 0u;
            float x = v.x / s, y = v.y / s;
            if (v.z < 0f) { float ox = (1f - Mathf.Abs(y)) * (x >= 0f ? 1f : -1f), oy = (1f - Mathf.Abs(x)) * (y >= 0f ? 1f : -1f); x = ox; y = oy; }
            uint qx = (uint)(ushort)(short)Mathf.RoundToInt(Mathf.Clamp(x, -1f, 1f) * 32767f);
            uint qy = (uint)(ushort)(short)Mathf.RoundToInt(Mathf.Clamp(y, -1f, 1f) * 32767f);
            return qx | (qy << 16);
        }

        /// <summary>Min-heap insert of the best `cap` (score, index) pairs (RtLamps.DirectCandidates).</summary>
        internal static void HeapAdd(int[] hi, float[] hs, ref int hn, int cap, int i, float s)
        {
            if (hn < cap)
            {
                int k = hn++;
                hi[k] = i; hs[k] = s;
                while (k > 0) { int p = (k - 1) >> 1; if (hs[p] <= hs[k]) break; Swap(hi, hs, k, p); k = p; }
                return;
            }
            if (!(s > hs[0])) return;
            hi[0] = i; hs[0] = s;
            int j = 0;
            while (true)
            {
                int l = 2 * j + 1, r = l + 1, m = j;
                if (l < hn && hs[l] < hs[m]) m = l;
                if (r < hn && hs[r] < hs[m]) m = r;
                if (m == j) return;
                Swap(hi, hs, j, m); j = m;
            }
        }
        private static void Swap(int[] hi, float[] hs, int a, int b) { int t = hi[a]; hi[a] = hi[b]; hi[b] = t; float u = hs[a]; hs[a] = hs[b]; hs[b] = u; }

        // ============================================================================================ state: exact tier
        private static readonly Light[] _light = new Light[MaxTracked];
        private static readonly int[] _src = new int[MaxTracked], _tier = new int[MaxTracked], _lampIdx = new int[MaxTracked];
        private static readonly bool[] _own = new bool[MaxTracked], _flash = new bool[MaxTracked], _picked = new bool[MaxTracked],
                                        _applied = new bool[MaxTracked], _logged = new bool[MaxTracked];
        private static readonly float[] _w = new float[MaxTracked], _score = new float[MaxTracked], _cover = new float[MaxTracked],
                                         _bias = new float[MaxTracked], _savedStrength = new float[MaxTracked];
        private static readonly LightShadows[] _savedShadows = new LightShadows[MaxTracked];
        private static readonly bool[] _beam = new bool[MaxTracked];                         // spot light with an active VolumetricLight (this frame)
        private static readonly VolumetricLight[] _vol = new VolumetricLight[MaxTracked];    // the light's VolumetricLight (looked up once per slot)
        // synthetic slots (no Unity Light: explosion particle lights, RtSrcParticleLights): identity and this frame's values
        private static readonly bool[] _syn = new bool[MaxTracked];
        private static readonly object[] _synKey = new object[MaxTracked];
        private static readonly uint[] _synSeed = new uint[MaxTracked];
        private static readonly Vector3[] _synPos = new Vector3[MaxTracked];
        private static readonly Color[] _synColor = new Color[MaxTracked];
        private static readonly float[] _synI = new float[MaxTracked], _synR = new float[MaxTracked], _synW = new float[MaxTracked];
        private static int _n;
        private static float _lastTime = -1f;
        private static readonly RtLightDesc[] _rows = new RtLightDesc[NativeMax];
        internal static int RowCount;      // exact rows of this frame (Fill -> reserved0.w, RtLamps.Submit appends them), glow rows included
        private static int _exactOwn;      // of those, this file's own rows (the glow rows follow them)

        // ============================================================================================ state: stochastic tier
        private static readonly int[] _mIdx = new int[ManySlots];        // lamp index
        private static readonly float[] _mFade = new float[ManySlots], _mScore = new float[ManySlots];
        private static readonly bool[] _mSel = new bool[ManySlots];
        private static int _mN, _mGen = -1;
        private static int[] _slotOf = new int[0];                         // lamp index -> slot + 1 (checked against _mIdx; stale entries allowed)
        private static readonly RtLightDesc[] _mRows = new RtLightDesc[ManyMax];
        internal static int ManyCount;     // stochastic rows of this frame (Fill -> lights.w bits 8..15)

        // lamp candidates of this frame
        private static readonly int[] _cIdx = new int[MaxCand];
        private static readonly float[] _cScore = new float[MaxCand];
        private static readonly int[] _skips = new int[3];
        private static readonly Plane[] _planes = new Plane[6];
        private static int _worldMask = -1;
        private static float _tanX = 1f, _tanY = 1f, _usedCover, _usedFlash;
        // fires (G3): best few still unshadowed flicker lamps of this frame; flicker test cached per lamp index (0 unknown, 1 yes, 2 no)
        private static readonly int[] _fIdx = new int[MaxFireCand];
        private static readonly float[] _fScore = new float[MaxFireCand];
        private static sbyte[] _fireOf = new sbyte[0];
        private static int _fireGen = -1;

        // stats
        private static int _stFrames, _stRows, _stOwn, _stFlash, _stTake, _stMany, _stCand, _stShadowed, _stMoving, _stSkipIr, _stTrim, _stCookie, _stMask, _stPicked, _stSkipVol, _stBeam;
        private static int _stParticle, _stParticleCand, _stFire, _stFireCand;
        private static float _stCover, _stFlashCover;
        private static long _stTicks;
        private static float _lastLog = -100f;
        private static int _detailN;

        /// <summary>RT_FF_LIGHTS is needed for the native to copy the rows even when lamp bounce is off.</summary>
        internal static uint FrameFlags() => RowCount > 0 || ManyCount > 0 || _n > 0 || _mN > 0 ? RtNative.FfLights : 0u;

        private static bool Many => RtHost.NativeDirectShadowsMany;
        private static bool WantedExact => RtHost.NativeDirectShadows && Enabled != null && Enabled.Value && RtFrame.I(PerFrame, 4) > 0;   // an older ToastRT.dll: off
        private static bool WantedMany => Many && AllLamps != null && AllLamps.Value && RtFrame.I(ManyRows, 32) > 0;

        /// <summary>The light sources keep their light-shadow tables only while this is true (muzzle / pool postfixes).</summary>
        internal static bool WantsSources => !Broken && Many && WantedExact && RtFrame.Drawing;

        // ---- guarded entry points for RtCamera: a fault switches only this feature off (logged once), never ray tracing
        internal static bool Broken;
        internal static void SafePreCull(Camera cam) { if (Broken) return; try { PreCull(cam); } catch (Exception e) { Fault("PreCull", e); } }
        internal static void SafeRestore() { try { Restore(); } catch (Exception e) { Fault("Restore", e); } }
        internal static void SafeFill(ref RtFrameConstants g)
        {
            RowCount = 0; ManyCount = 0;
            if (Broken) { g.reserved0.w = 0u; return; }
            try { Fill(ref g); }
            catch (Exception e) { Fault("Fill", e); RowCount = 0; ManyCount = 0; g.reserved0.w = 0u; g.lights.w &= 0xFFu; }
        }
        private static void Fault(string where, Exception e)
        {
            if (Broken) return;
            Broken = true;
            try { Restore(); } catch (Exception) { }
            RowCount = 0; ManyCount = 0;
            RtModule.Log("[direct] error in " + where + ", ray-traced light shadows off for this session (the game's own shadows stay): " + e);
        }

        /// <summary>FPS camera OnPreCull (frame decided to draw): pick both tiers, fade, and switch the game's own shadow of the exact
        /// tier's lights off for this camera. Never throws into the game (RtCamera guards it).</summary>
        internal static void PreCull(Camera cam)
        {
            long t0 = Stopwatch.GetTimestamp();
            Restore();
            float now = Time.unscaledTime, dt = _lastTime < 0f ? 0f : Mathf.Min(now - _lastTime, 0.25f);
            _lastTime = now;
            bool exact = WantedExact, many = WantedMany;
            int nCand = Track(cam, exact, many);
            int k = exact ? Mathf.Clamp(RtFrame.I(PerFrame, 4), 0, NativeMax) : 0;
            float budget = Mathf.Max(RtFrame.F(Budget, 1f), 0f), flashBudget = Mathf.Max(RtFrame.F(FlashBudget, 1f), 0f);
            _stPicked += AdmitSplit(_tier, _score, _cover, _picked, _n, k, budget, flashBudget, out _usedCover, out _usedFlash);
            _stCover += _usedCover; _stFlashCover += _usedFlash;
            float fade = RtFrame.F(FadeSeconds, 0.25f);
            bool keep = RtFrame.B(KeepGameMaps, false);
            for (int i = 0; i < _n; i++)
            {
                _w[i] = _flash[i] ? (_picked[i] ? 1f : 0f) : FadeStep(_w[i], _picked[i], dt, fade);
                Light l = _light[i];
                _beam[i] = false;
                if (_w[i] <= 0f || l == null) continue;
                if (l.shadows == LightShadows.None) continue;   // no game shadow: nothing to take over (flashes, lights beyond the game's shadow distance)
                // without the SetupSpotLight postfix the beam could not get its strength back: the old path (shadows None at w = 1)
                _beam[i] = BeamHook && l.type == LightType.Spot && VolActive(_vol[i]);
                _applied[i] = ApplyCore(l, _w[i], keep, _beam[i], ref _savedStrength[i], ref _savedShadows[i], GetS, SetS, GetSh, SetSh);
                _stTake++;
                if (_beam[i]) _stBeam++;
                if (!_logged[i]) { _logged[i] = true; if (_detailN < 40) { _detailN++; Detail(l, _own[i], _src[i], _savedStrength[i], _savedShadows[i], _beam[i]); } }
            }
            Compact();
            PickMany(many ? nCand : 0, dt);
            _stTicks += Stopwatch.GetTimestamp() - t0;
        }

        /// <summary>FPS camera OnPostRender / detach: the game's own shadow values back (exactly what it had).</summary>
        internal static void Restore()
        {
            for (int i = 0; i < _n; i++)
            {
                if (!_applied[i]) continue;
                _applied[i] = false;
                Light l = _light[i];
                if (l == null) continue;
                RestoreCore(l, _savedStrength[i], _savedShadows[i], GetS, SetS, GetSh, SetSh);
            }
        }

        // the Unity side of ApplyCore / RestoreCore (static delegates: no allocation; the offline test passes a fake light)
        private static readonly Func<Light, float> GetS = l => l.shadowStrength;
        private static readonly Action<Light, float> SetS = (l, v) => l.shadowStrength = v;
        private static readonly Func<Light, LightShadows> GetSh = l => l.shadows;
        private static readonly Action<Light, LightShadows> SetSh = (l, v) => l.shadows = v;
        private static readonly Func<Light, bool> Dead = l => l == null;

        /// <summary>Saves what the game set for this frame and applies weight w. Returns true (= must be restored).</summary>
        internal static bool ApplyCore<TL>(TL l, float w, bool keepMaps, bool beam, ref float savedStrength, ref LightShadows savedShadows,
                                           Func<TL, float> getS, Action<TL, float> setS, Func<TL, LightShadows> getSh, Action<TL, LightShadows> setSh)
        {
            savedStrength = getS(l); savedShadows = getSh(l);
            float st; LightShadows sh;
            GameShadow(w, savedStrength, savedShadows, keepMaps, beam, out st, out sh);
            if (st != savedStrength) setS(l, st);
            if (sh != savedShadows) setSh(l, sh);
            return true;
        }

        /// <summary>Puts back exactly what ApplyCore saved.</summary>
        internal static void RestoreCore<TL>(TL l, float savedStrength, LightShadows savedShadows,
                                             Func<TL, float> getS, Action<TL, float> setS, Func<TL, LightShadows> getSh, Action<TL, LightShadows> setSh)
        {
            if (getS(l) != savedStrength) setS(l, savedStrength);
            if (getSh(l) != savedShadows) setSh(l, savedShadows);
        }

        /// <summary>Detach / RT off: restore and forget (the next start fades in again).</summary>
        internal static void Reset()
        {
            Restore();
            for (int i = 0; i < MaxTracked; i++) { _light[i] = null; _vol[i] = null; _w[i] = 0f; _picked[i] = false; _logged[i] = false; _applied[i] = false; _beam[i] = false; _syn[i] = false; _synKey[i] = null; }
            _n = 0; RowCount = 0; ManyCount = 0; _mN = 0; _lastTime = -1f;
            RtSrcExplosions.DirectPool.Clear();
            RtSrcParticleLights.Clear();
        }

        // ============================================================================================ candidates
        /// <summary>Scores every candidate of the exact tier into the tracked slots (0 = not a candidate this frame) and collects the
        /// stochastic lamp candidates into _cIdx / _cScore. Returns the number of stochastic candidates.</summary>
        private static int Track(Camera cam, bool exact, bool many)
        {
            for (int i = 0; i < _n; i++) { _score[i] = 0f; _cover[i] = 0f; }
            if (cam == null || (!exact && !many)) return 0;
            Transform ct = cam.transform;
            Vector3 cp = ct.position;
            GeometryUtility.CalculateFrustumPlanes(cam, _planes);
            Matrix4x4 P = cam.projectionMatrix;
            _tanX = P.m00 != 0f ? Mathf.Abs(1f / P.m00) : 1f; _tanY = P.m11 != 0f ? Mathf.Abs(1f / P.m11) : 1f;
            bool others = RtFrame.B(Others, true), wide = Many;
            float bias = RtFrame.F(EndBiasOthers, 0.3f);

            if (exact)
            {
                // flashlights, weapon and helmet lights (beam on), own and others
                var beams = RtSrcTactical.DirectBeams; var own = RtSrcTactical.DirectOwn;
                for (int j = beams.Count - 1; j >= 0; j--)
                {
                    Light l = beams[j];
                    if (l == null) { RtSrcTactical.RemoveBeam(j); continue; }
                    bool o = own[j];
                    if (!o && !others) continue;
                    Consider(l, cp, SrcTactical, o ? TierOwn : TierMoving, o, false, -1, HeldGap(o, !o && RtSrcTactical.HeldByLiving(j), bias));
                }
                if (wide)
                {
                    // muzzle flashes of recent shots (the live Light: on only while the game's flash lasts)
                    bool ownMuzzle = RtFrame.B(OwnMuzzle, false);
                    float t = Time.time;
                    for (int k = 0; k < RtSrcMuzzle.FlashN; k++)
                    {
                        if (t - RtSrcMuzzle.FlashAt[k] > FlashRecent) continue;
                        MuzzleLight ml = RtSrcMuzzle.FlashLight[k];
                        if (ml == null) continue;
                        bool o = RtSrcMuzzle.FlashOwn[k];
                        if (o ? !ownMuzzle : !others) continue;
                        Light[] ls = ml.Lights;
                        if (ls == null) continue;
                        for (int q = 0; q < ls.Length; q++) if (ls[q] != null) Consider(ls[q], cp, SrcMuzzle, o ? TierOwn : TierFlash, o, true, -1, o ? 0f : bias);
                    }
                    // the game's pool lights (grenades, flashbangs, bursting lamps)
                    PoolTracker<Light> pool = RtSrcExplosions.DirectPool;
                    pool.Expire(t, Dead);
                    for (int k = 0; k < pool.Count; k++) Consider(pool.Light(k), cp, SrcPool, TierFlash, false, true, -1, 0f);
                    // explosion flashes from particle Lights modules (rebuilt from the live particles, no Unity Light)
                    if (RtFrame.B(Particle, true))
                    {
                        int np = RtSrcParticleLights.Gather(t, RtFrame.F(ParticleSafety, 0.9f));
                        _stParticleCand += np;
                        for (int k = 0; k < np; k++) ConsiderSyn(ref RtSrcParticleLights.Cands[k], cp);
                    }
                    // flares
                    var fl = RtSrcFlares.DirectLights;
                    for (int k = fl.Count - 1; k >= 0; k--)
                    {
                        Light l = fl[k];
                        if (l == null) { fl.RemoveAt(k); continue; }
                        Consider(l, cp, SrcFlare, TierMoving, false, false, -1, 0f);
                    }
                }
            }
            if (!wide) return 0;

            // lamps: still ones with a game shadow -> exact tier; the rest of the still ones -> stochastic candidates
            if (_worldMask < 0) _worldMask = WorldMask();
            _skips[0] = _skips[1] = _skips[2] = 0;
            float reach = RtFrame.F(RtLampsConfig.LampRange, 60f);
            int n = RtLamps.DirectCandidates(cp, _planes, reach, _worldMask, _cIdx, _cScore, _skips);
            _stCookie += _skips[RtLamps.DirSkipCookie]; _stMask += _skips[RtLamps.DirSkipMask]; _stSkipIr += _skips[RtLamps.DirSkipIr];
            _stCand += n;
            bool fires = exact && RtFrame.B(Fires, true);
            if (RtLamps.Generation != _fireGen) { _fireGen = RtLamps.Generation; Array.Clear(_fireOf, 0, _fireOf.Length); }
            int fn = 0;
            int m = 0;
            for (int j = 0; j < n; j++)
            {
                int li = _cIdx[j];
                Vector3 pos, fwd; float range, cosO; uint rOct; bool spot, moving;
                Light l = RtLamps.DirectLamp(li, out pos, out fwd, out range, out cosO, out rOct, out spot, out moving);
                if (l == null || !l.isActiveAndEnabled || !(l.intensity > 0f)) continue;
                float s = GameStrength(l.shadows, l.shadowStrength);
                if (s > 0f) _stShadowed++;
                if (moving)
                {
                    if (s > 0f && exact) Consider(l, cp, SrcLamp, TierMoving, false, false, li, 0f);
                    else _stMoving++;
                    continue;
                }
                if (s > 0f && exact) Consider(l, cp, SrcLamp, TierLamp, false, false, li, 0f);
                else if (fires && FireCandidate(s, IsFire(li, l))) HeapAdd(_fIdx, _fScore, ref fn, MaxFireCand, li, _cScore[j]);
                float sc = _cScore[j] * (1f - s);
                if (!many || !(sc > 0f)) continue;
                _cIdx[m] = li; _cScore[m] = sc; m++;
            }
            // fires: the strongest few, lowest exact tier (whatever is left of the steady budget after the shadowed lamps)
            _stFireCand += fn;
            for (int j = 0; j < fn; j++)
            {
                Vector3 pos, fwd; float range, cosO; uint rOct; bool spot, moving;
                Light l = RtLamps.DirectLamp(_fIdx[j], out pos, out fwd, out range, out cosO, out rOct, out spot, out moving);
                if (l != null) Consider(l, cp, SrcLamp, TierFire, false, false, _fIdx[j], 0f);
            }
            return m;
        }

        /// <summary>Shadow-ray end gap of a tactical light. Own lights: 0 (the native default; the own body is left out
        /// by RT_LIGHTF_SKIP_LOCAL instead). Another character's light: "gap at held lights" only while a living character holds it, so
        /// its own body does not black it out; a dead bot's light (the game keeps it on) or a dropped weapon's: 0, so a corpse lying on
        /// the light shadows it as the game's own shadow map did, instead of the light washing out the room.</summary>
        internal static float HeldGap(bool own, bool heldByLiving, float gap) => own || !heldByLiving ? 0f : Mathf.Max(gap, 0f);

        /// <summary>A still lamp becomes a fire candidate of the exact tier: it flickers (LightFlicker / FlickeringLights: fires,
        /// candles, torches) and the game draws it without a shadow (s = 0).</summary>
        internal static bool FireCandidate(float gameStrength, bool flicker) => flicker && !(gameStrength > 0f);

        /// <summary>Does lamp li flicker (a LightFlicker or FlickeringLights next to its Light)? Looked up once per lamp per lamp table.</summary>
        private static bool IsFire(int li, Light l)
        {
            if (li < 0) return false;
            if (li >= _fireOf.Length) { var a = new sbyte[Mathf.Max(li + 1, _fireOf.Length * 2, 256)]; Array.Copy(_fireOf, a, _fireOf.Length); _fireOf = a; }   // grows a few times per raid at most
            if (_fireOf[li] == 0)
                _fireOf[li] = (sbyte)(l.GetComponent<EFT.Visual.LightFlicker>() != null || l.GetComponent<FlickeringLights>() != null ? 1 : 2);
            return _fireOf[li] == 1;
        }

        /// <summary>One synthetic flash candidate (an explosion particle light): frustum, coverage and score as Consider, no Unity
        /// Light (nothing of the game's to switch off: Unity gives these lights no shadow).</summary>
        private static void ConsiderSyn(ref RtSrcParticleLights.Cand c, Vector3 cp)
        {
            if (c.key == null || !(c.intensity > 0f) || !(c.range > 0f) || !(c.weight > 0f)) return;
            if (!SphereInFrustum(_planes, c.pos, c.range)) return;
            float cover = Coverage(c.pos - cp, c.range, false, -1f, _tanX, _tanY);
            if (!(cover > 0f)) return;
            int i = SlotSyn(c.key, c.seed);
            if (i < 0) return;
            float lum = (0.2126f * c.color.r + 0.7152f * c.color.g + 0.0722f * c.color.b) * c.intensity * c.weight;
            _src[i] = SrcParticle; _tier[i] = TierFlash; _own[i] = false; _flash[i] = true; _lampIdx[i] = -1;
            _bias[i] = RtSrcParticleLights.EndBias;
            _synPos[i] = c.pos; _synColor[i] = c.color; _synI[i] = c.intensity; _synR[i] = c.range; _synW[i] = c.weight;
            _cover[i] = cover;
            _score[i] = Score(false, lum, c.range, Vector3.Distance(c.pos, cp));
        }

        private static int SlotSyn(object key, uint seed)
        {
            for (int i = 0; i < _n; i++) if (_syn[i] && _synSeed[i] == seed && ReferenceEquals(_synKey[i], key)) return i;
            if (_n >= MaxTracked) return -1;
            int k = _n++;
            _light[k] = null; _vol[k] = null; _syn[k] = true; _synKey[k] = key; _synSeed[k] = seed;
            _w[k] = 0f; _picked[k] = false; _applied[k] = false; _logged[k] = true; _lampIdx[k] = -1; _beam[k] = false;
            return k;
        }

        /// <summary>One exact-tier candidate: about 6 property reads; out of view (other than own lights) = not a candidate.</summary>
        private static void Consider(Light l, Vector3 cp, int src, int tier, bool own, bool flash, int lampIdx, float endBias)
        {
            if (!l.isActiveAndEnabled) return;
            float I = l.intensity;
            if (!(I > 0f) || l.cullingMask == 0) return;
            LightType t = l.type;
            if (t != LightType.Spot && t != LightType.Point) return;
            Color c = l.color;
            if (IsIr(c)) { _stSkipIr++; return; }
            // point light with a shadowed volumetric beam: left to the game (read after Restore, so these are the game's values)
            if (t == LightType.Point && l.shadows != LightShadows.None && SkipPointBeam(true, VolActive(l.GetComponent<VolumetricLight>()), l.shadows))
            { _stSkipVol++; return; }
            Vector3 p = l.transform.position;
            float r = l.range;
            bool spot = t == LightType.Spot;
            float cover = 0f;
            if (own || SphereInFrustum(_planes, p, r))
                cover = Coverage(p - cp, r, spot, spot ? Mathf.Cos(0.5f * l.spotAngle * Mathf.Deg2Rad) : -1f, _tanX, _tanY);
            if (!own && !(cover > 0f)) return;
            int i = Slot(l);
            if (i < 0) return;
            float lum = (0.2126f * c.r + 0.7152f * c.g + 0.0722f * c.b) * I;
            _src[i] = src; _tier[i] = tier; _own[i] = own; _flash[i] = flash; _lampIdx[i] = lampIdx; _bias[i] = endBias;
            _cover[i] = cover;
            _score[i] = Score(false, lum, r, Vector3.Distance(p, cp));
            if (own && !(_score[i] > 0f)) _score[i] = 1e-6f;
        }

        private static int Slot(Light l)
        {
            for (int i = 0; i < _n; i++) if (ReferenceEquals(_light[i], l)) return i;
            if (_n >= MaxTracked) return -1;
            int k = _n++;
            _light[k] = l; _w[k] = 0f; _picked[k] = false; _applied[k] = false; _logged[k] = false; _lampIdx[k] = -1; _beam[k] = false;
            _syn[k] = false; _synKey[k] = null;
            _vol[k] = l.GetComponent<VolumetricLight>();
            return k;
        }

        // drop slots that are faded out and not picked, or destroyed (after Restore has run for them: not applied)
        private static void Compact()
        {
            int o = 0;
            for (int i = 0; i < _n; i++)
            {
                bool keep = (_light[i] != null || _syn[i]) && (_w[i] > 0f || _picked[i] || _score[i] > 0f);
                if (!keep && _applied[i]) keep = true;   // still holds the game's values this frame
                if (!keep) continue;
                if (o != i)
                {
                    _light[o] = _light[i]; _src[o] = _src[i]; _tier[o] = _tier[i]; _lampIdx[o] = _lampIdx[i]; _own[o] = _own[i]; _flash[o] = _flash[i];
                    _w[o] = _w[i]; _picked[o] = _picked[i]; _applied[o] = _applied[i]; _logged[o] = _logged[i]; _bias[o] = _bias[i];
                    _score[o] = _score[i]; _cover[o] = _cover[i]; _savedStrength[o] = _savedStrength[i]; _savedShadows[o] = _savedShadows[i];
                    _vol[o] = _vol[i]; _beam[o] = _beam[i];
                    _syn[o] = _syn[i]; _synKey[o] = _synKey[i]; _synSeed[o] = _synSeed[i]; _synPos[o] = _synPos[i]; _synColor[o] = _synColor[i];
                    _synI[o] = _synI[i]; _synR[o] = _synR[i]; _synW[o] = _synW[i];
                }
                o++;
            }
            for (int i = o; i < _n; i++) { _light[i] = null; _vol[i] = null; _applied[i] = false; _beam[i] = false; _syn[i] = false; _synKey[i] = null; }
            _n = o;
        }

        /// <summary>The ray-traced scene's world layers (RtSceneFilter.TracedLayer): Default, 11, HighPolyCollider, CullingMask.</summary>
        private static int WorldMask()
        {
            int m = 1 | (1 << 11);
            int h = LayerMask.NameToLayer("HighPolyCollider"), c = LayerMask.NameToLayer("CullingMask");
            if (h >= 0) m |= 1 << h;
            if (c >= 0) m |= 1 << c;
            return m;
        }

        // ============================================================================================ stochastic pick
        /// <summary>Stochastic tier: the n candidates in _cIdx / _cScore (still lamps, not exact) -> slots, pick with hysteresis,
        /// fade 0.3 s. Lamps the exact tier holds (picked or fading) are left out.</summary>
        private static void PickMany(int n, float dt)
        {
            if (RtLamps.Generation != _mGen) { _mGen = RtLamps.Generation; _mN = 0; }
            for (int s = 0; s < _mN; s++) _mScore[s] = 0f;
            for (int j = 0; j < n; j++)
            {
                int li = _cIdx[j];
                if (InExact(li)) continue;
                int s = SlotOfLamp(li);
                if (s < 0) continue;
                _mScore[s] = _cScore[j];
            }
            int cap = Mathf.Clamp(RtFrame.I(ManyRows, 32), 0, ManyMax);
            ManyPickCore(_mScore, _mSel, _mN, n > 0 ? cap : 0);
            float step = Mathf.Max(dt, 0f) / ManyFadeSeconds;
            int o = 0;
            for (int s = 0; s < _mN; s++)
            {
                _mFade[s] = Mathf.Clamp01(_mSel[s] ? _mFade[s] + step : _mFade[s] - step);
                if (InExact(_mIdx[s])) _mFade[s] = 0f;   // the exact tier took it: one or the other, never both
                if (!_mSel[s] && _mFade[s] <= 0f) continue;
                if (o != s) { _mIdx[o] = _mIdx[s]; _mFade[o] = _mFade[s]; _mScore[o] = _mScore[s]; _mSel[o] = _mSel[s]; }
                if (_mIdx[o] < _slotOf.Length) _slotOf[_mIdx[o]] = o + 1;
                o++;
            }
            _mN = o;
        }

        private static bool InExact(int lampIdx)
        {
            for (int i = 0; i < _n; i++) if (_lampIdx[i] == lampIdx && (_picked[i] || _w[i] > 0f)) return true;
            return false;
        }

        private static int SlotOfLamp(int li)
        {
            if (li < 0) return -1;
            if (li >= _slotOf.Length) { int[] a = new int[Mathf.Max(li + 1, _slotOf.Length * 2, 256)]; Array.Copy(_slotOf, a, _slotOf.Length); _slotOf = a; }   // grows a few times per raid at most
            int s = _slotOf[li] - 1;
            if (s >= 0 && s < _mN && _mIdx[s] == li) return s;
            if (_mN >= ManySlots) return -1;
            s = _mN++;
            _mIdx[s] = li; _mFade[s] = 0f; _mScore[s] = 0f; _mSel[s] = false;
            _slotOf[li] = s + 1;
            return s;
        }

        // ============================================================================================ rows
        /// <summary>RtCamera.Fill (OnPreRender, after the lamps, the hints and RtLamps.FillConstants): this frame's rows of both tiers,
        /// clamped to the 256-row budget; reserved0.w = exact rows, lights.w bits 8..27 = the stochastic tier. Values read now are
        /// the ones the game's light pass uses.</summary>
        internal static void Fill(ref RtFrameConstants g)
        {
            long t0 = Stopwatch.GetTimestamp();
            int exact = 0, many = 0;
            float rad = RtFrame.F(EmitterRadius, 0f);
            for (int i = 0; i < _n && exact < NativeMax; i++)
            {
                if (_syn[i])
                {
                    // explosion particle light: this frame's rebuilt values; weight = admission (1 / 0) x the safety weight
                    if (_w[i] <= 0f) continue;
                    _rows[exact++] = Row(_synPos[i], Vector3.forward, Vector3.right, false, _synR[i], 0f, _synColor[i], _synI[i], _w[i] * _synW[i],
                                         _bias[i], Mathf.Max(rad, RtSrcParticleLights.EmitterRadius));
                    _stFlash++; _stParticle++;
                    continue;
                }
                Light l = _light[i];
                if (_w[i] <= 0f || l == null || !l.isActiveAndEnabled) continue;
                float I = l.intensity;
                if (!(I > 0f)) continue;
                Transform t = l.transform;
                RtLightDesc d = Row(t.position, t.forward, t.right, l.type == LightType.Spot, l.range, l.spotAngle, l.color, I, _w[i], _bias[i], rad);
                if (_lampIdx[i] >= 0) d.cookie = LampId(_lampIdx[i]);
                d.typeFlags = RtSkin.OwnRowFlags(d.typeFlags, _own[i], RtHost.NativeSkin);   // skinned characters: own gun / body never shadow own light
                _rows[exact++] = d;
                if (_own[i]) _stOwn++;
                if (_flash[i]) _stFlash++;
                if (_tier[i] == TierFire) _stFire++;
            }
            int cap = Mathf.Clamp(RtFrame.I(ManyRows, 32), 0, ManyMax);
            int limit = Mathf.Min(ManyMax, cap + cap / 4);   // rows fading out may go a quarter over the cap
            for (int pass = 0; pass < 2; pass++)              // picked rows first, then the ones fading out
                for (int s = 0; s < _mN && many < limit; s++)
                {
                    if (_mSel[s] != (pass == 0) || _mFade[s] <= 0f) continue;
                    int li = _mIdx[s];
                    Vector3 pos, fwd; float range, cosO; uint rOct; bool spot, moving;
                    Light l = RtLamps.DirectLamp(li, out pos, out fwd, out range, out cosO, out rOct, out spot, out moving);
                    if (l == null || !l.isActiveAndEnabled) { _mFade[s] = 0f; continue; }   // switched off / destroyed: gone at once
                    float I = l.intensity;
                    if (!(I > 0f)) continue;
                    float w = ManyWeight(GameStrength(l.shadows, l.shadowStrength), _mFade[s]);
                    if (!(w > 0f)) continue;
                    _mRows[many++] = ManyRow(pos, fwd, rOct, spot, range, cosO, l.color, I, w, rad, LampId(li));
                }
            int glow = RtGlow.SafeFill(exact, ref g);   // glowing surfaces: EMIT_ADD rows after these rows in the exact block (trimmed first)
            int e, a, m;   // the area records (RtAreaShadows.SafePrepare ran before) rank above the stochastic rows
            RowBudget((int)g.lights.x, (int)g.reserved0.y, exact + glow, RtAreaShadows.WantRecords, many, out e, out a, out m);
            _exactOwn = Mathf.Min(exact, e); RtGlow.Trimmed(e - _exactOwn);
            _stTrim += (exact - _exactOwn) + (many - m);
            RowCount = e; ManyCount = m;
            g.reserved0.w = (uint)e;
            g.lights.w = LightsW(g.lights.w, m, RtFrame.I(ManyRays, 1), RtFrame.I(ManyHistory, 16), RtFrame.B(RtConfig.Checkerboard, true));
            _stFrames++; _stRows += _exactOwn; _stMany += m;
            _stTicks += Stopwatch.GetTimestamp() - t0;
            StatsTick();
        }

        /// <summary>RtLamps.Submit: append this frame's rows (exact, then stochastic) at desc[start..]; returns how many.</summary>
        internal static int CopyRows(RtLightDesc[] desc, int start)
        {
            int n = 0, own = Mathf.Min(_exactOwn, RowCount);
            for (int i = 0; i < own && start + n < desc.Length; i++) desc[start + n++] = _rows[i];
            n += RtGlow.CopyRows(desc, start + n, RowCount - own);   // glow rows (RowCount counts both)
            for (int i = 0; i < ManyCount && start + n < desc.Length; i++) desc[start + n++] = _mRows[i];
            return n;
        }

        // ============================================================================================ volumetric beams
        internal static bool BeamHook;          // the SetupSpotLight postfix is installed
        private static int _shadowStrengthId = -1;   // Shader.PropertyToID("_ShadowStrength"), looked up on first use (no Unity call in the type initializer)

        private static bool VolActive(VolumetricLight v) => v != null && v.isActiveAndEnabled;

        /// <summary>Called by RtModule: postfix on VolumetricLight.SetupSpotLight(VolumetricLightRenderer, Matrix4x4). Never throws;
        /// without it the volumetric beam of a shadowed light is drawn unshadowed.</summary>
        internal static void Install(Harmony h, Action<string> warn)
        {
            try
            {
                var m = AccessTools.DeclaredMethod(typeof(VolumetricLight), nameof(VolumetricLight.SetupSpotLight), new[] { typeof(VolumetricLightRenderer), typeof(Matrix4x4) });
                if (m == null) throw new MissingMethodException("VolumetricLight.SetupSpotLight(VolumetricLightRenderer, Matrix4x4)");
                h.Patch(m, postfix: new HarmonyMethod(AccessTools.Method(typeof(RtDirect), nameof(SetupSpotLightPostfix))));
                BeamHook = true;
                RtModule.Log("[direct] beam hook installed (VolumetricLight.SetupSpotLight): flashlight beams keep the game's shadow");
            }
            catch (Exception e)
            {
                BeamHook = false;
                warn?.Invoke("[direct] beam hook not installed (" + e.Message + "): volumetric beams of ray-traced shadowed lights are drawn unshadowed");
            }
        }

        // FPS camera OnPreRender (VolumetricLightRenderer.OnPreRender -> VolumetricLightPreRender -> SetupSpotLight), i.e. between
        // our PreCull and Restore: the game has just copied the lowered light strength into the beam's material; put its own back.
        private static void SetupSpotLightPostfix(VolumetricLight __instance, VolumetricLightRenderer renderer)
        {
            if (Broken || _n == 0 || __instance == null || renderer == null || renderer.IsOptic) return;   // scopes: untouched
            try
            {
                Light l = __instance.Light;
                if (l == null) return;
                for (int i = 0; i < _n; i++)
                {
                    if (!ReferenceEquals(_light[i], l)) continue;
                    Material mat = __instance.VolumetricMaterial;
                    if (mat == null) return;
                    if (_shadowStrengthId == -1) _shadowStrengthId = Shader.PropertyToID("_ShadowStrength");
                    BeamPostfixCore(mat, renderer.IsOptic, _applied[i], _beam[i], l.shadows, _savedStrength[i], SetMatStrength);
                    return;
                }
            }
            catch (Exception e) { Fault("SetupSpotLight postfix", e); }
        }
        private static readonly Action<Material, float> SetMatStrength = (m, v) => m.SetFloat(_shadowStrengthId, v);

        // ============================================================================================ log
        private static readonly string[] SrcName = { "flashlight", "muzzle flash", "pool light", "flare", "lamp" };

        private static void Detail(Light l, bool own, int src, float strength, LightShadows shadows, bool beam)
        {
            try
            {
                Transform root = l.transform.root;
                RtModule.Log("[direct] shadow taken over: " + SrcName[Mathf.Clamp(src, 0, SrcName.Length - 1)] + " '" + l.name + "' under '" + (root != null ? root.name : "?") + "'" + (own ? " (OWN)" : "")
                             + ": " + l.type + " " + l.range.ToString("0.#") + " m" + (l.type == LightType.Spot ? " " + l.spotAngle.ToString("0") + " deg" : "")
                             + ", intensity " + l.intensity.ToString("0.00") + ", colour " + l.color.ToString("F2")
                             + ", game shadows " + shadows + " strength " + strength.ToString("0.00") + ", culling mask 0x" + l.cullingMask.ToString("x")
                             + ", cookie " + (l.cookie != null ? "'" + l.cookie.name + "'" : "none") + ", volumetric " + (l.GetComponent<VolumetricLight>() != null ? "yes" : "no")
                             + (beam ? " (beam keeps the game's shadow map, strength >= " + BeamEpsilon.ToString("0.###") + ")" : ""));
            }
            catch (Exception e) { RtModule.Log("[direct] detail failed: " + e.Message); }
        }

        private static void StatsTick()
        {
            float now = Time.unscaledTime;
            if (now - _lastLog < 10f) return;
            _lastLog = now;
            if (_stFrames > 0 && (_stRows > 0 || _stMany > 0 || _n > 0 || _mN > 0))
            {
                float f = _stFrames;
                double ms = _stTicks * 1000.0 / Stopwatch.Frequency / f;
                RtModule.Log("[direct] " + _stFrames + " frames: exact " + (_stRows / f).ToString("0.00") + " rows per frame (" + (_stOwn / f).ToString("0.00") + " own, "
                             + (_stFlash / f).ToString("0.00") + " flashes incl. " + (_stParticle / f).ToString("0.00") + " particle lights, " + (_stFire / f).ToString("0.00") + " fires, "
                             + (_stTake / f).ToString("0.00") + " game shadows taken over), coverage "
                             + (_stCover / f).ToString("0.00") + " of " + RtFrame.F(Budget, 1f).ToString("0.#") + " screens, flash budget " + (_stFlashCover / f).ToString("0.00")
                             + " of " + RtFrame.F(FlashBudget, 1f).ToString("0.#") + " screens, picks " + _stPicked
                             + "; candidates per frame: particle lights " + (_stParticleCand / f).ToString("0.00") + " (" + RtSrcParticleLights.StatSystems + " light systems in "
                             + RtSrcParticleLights.StatMediators + " effects, " + RtSrcParticleLights.StatSkipShadowed + " with a game shadow left out), fires " + (_stFireCand / f).ToString("0.0")
                             + "; stochastic " + (_stMany / f).ToString("0.00") + " rows per frame of " + (_stCand / f).ToString("0.0") + " lamp candidates"
                             + "; lamps in view left out per frame: " + (_stCookie / f).ToString("0.0") + " cookie, " + (_stMask / f).ToString("0.0") + " culling mask, "
                             + (_stMoving / f).ToString("0.0") + " moving; game-shadowed lamps " + (_stShadowed / f).ToString("0.0") + " per frame; infrared left out " + _stSkipIr
                             + "; beams kept shadowed " + (_stBeam / f).ToString("0.00") + " per frame, point lights with a shadowed beam left out " + _stSkipVol
                             + (_stTrim > 0 ? "; rows trimmed by the 256-row budget " + _stTrim : "")
                             + "; main thread " + ms.ToString("0.000") + " ms per frame; exact " + (WantedExact ? "on" : "off") + " (up to " + RtFrame.I(PerFrame, 4)
                             + (RtFrame.B(Others, true) ? ", other players' lights too" : ", own lights only") + "), all lamps " + (WantedMany ? "on" : Many ? "off" : "not available with this DLL"));
            }
            _stFrames = _stRows = _stOwn = _stFlash = _stTake = _stMany = _stCand = _stShadowed = _stMoving = _stSkipIr = _stTrim = _stCookie = _stMask = _stPicked = _stSkipVol = _stBeam = 0;
            _stParticle = _stParticleCand = _stFire = _stFireCand = 0;
            _stCover = 0f; _stFlashCover = 0f; _stTicks = 0;
        }
    }
}
