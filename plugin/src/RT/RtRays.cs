// Per-frame ray constants: gMasks (instance mask per ray kind), gRay.x (RT_RF_* bits: the ray kinds that resolve leaves and
// alpha-tested geometry stochastically), gRay.zw (leaf test mode, GI leaf range) and gFoliage (opacity scale, min, max,
// leaf distance). Runs on the main thread every frame: config reads and struct stores only, no allocation.
using UnityEngine;

namespace ToastRT
{
    internal static class RtRays
    {
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit)]
        private struct Bits { [System.Runtime.InteropServices.FieldOffset(0)] public float F; [System.Runtime.InteropServices.FieldOffset(0)] public uint U; }
        private static Bits _bits;   // float -> uint bit cast without allocation
        internal const uint SunMask = RtNative.MaskWorld | RtNative.MaskFixture | RtNative.MaskFoliage | RtNative.MaskDoor;   // 0x2B
        internal const uint GiMask = SunMask | RtNative.MaskCharacter | RtNative.MaskSunless;                              // 0xBB
        internal const uint AoMask = GiMask;                                                                                // 0xBB
        internal const uint LampMask = RtNative.MaskWorld | RtNative.MaskFoliage | RtNative.MaskCharacter | RtNative.MaskDoor | RtNative.MaskSunless; // 0xB9
        internal const float OpacityMin = 0f, OpacityMax = 0.95f;            // shader clamp (decal rows carry about 0)
        internal const float VegOpacityMin = 0.05f, VegOpacityMax = 0.95f;   // RtFoliage clamps vegetation rows

        /// RT_RF_* bits for "Foliage in rays" (0 none, 1 GI + AO, 2 all secondary) and "Leaves in sun shadows".
        internal static uint RayFlags(int foliageInRays, bool leavesInSun)
        {
            uint rf = 0u;
            if (foliageInRays >= 1) rf |= RtNative.RfGi | RtNative.RfAo;
            if (foliageInRays >= 2) rf |= RtNative.RfSunHit | RtNative.RfLamp;
            if (leavesInSun) rf |= RtNative.RfSun;
            return rf;
        }

        /// Sun ray mask word (see RtRayMask in Rays.hlsli): masks.x bits 0..7 = the primary sun ray, bits 8..15 = extra bits for
        /// the sun-at-hit rays. Sun-at-hit rays always see the culling-mask layer (RtNative.MaskSunless), so bounce light does not
        /// leak through bunker walls; the primary sun ray skips that layer like the game's sun (cullingMask 0xFFD7FFFF) unless the
        /// setting is off.
        internal static uint SunWord(uint sun, bool skipCullingLayer) =>
            (skipCullingLayer ? sun : sun | RtNative.MaskSunless) | (RtNative.MaskSunless << 8);

        /// 1.5: with "Leaves in sun shadows" off, the primary sun ray skips tree / bush instances
        /// (RtNative.MaskFoliage) entirely, not just their leaves: the game's shadow maps (cascades + DistantShadow to 500 m, with
        /// alpha test and the game's own LOD) already draw the whole tree, and a trunk / branch shadow of ours inside the game's
        /// leaf shadow seeds the "Ray-traced shadow edges" select, which then lifts the game's leaf shadow around every trunk and
        /// branch (lit lattice / capsule outlines) and flickers where thin branches cross the seed
        /// threshold. The sun-at-hit rays keep the bit (extra byte), so bounced sunlight under trees is unchanged.
        internal static uint SunWordLeaves(uint word, bool leavesInSun) =>
            leavesInSun ? word : (word & ~RtNative.MaskFoliage) | (RtNative.MaskFoliage << 8);

        // skinned characters: the player's own view model and body (RT_MASK_LOCAL) are seen by GI, AO and lamp / light-shadow
        // rays, never by the sun word (the game's shadow maps keep drawing character sun shadows). An older DLL: unchanged masks.
        internal static uint LocalBits(bool nativeSkin) => nativeSkin ? RtNative.MaskLocal : 0u;

        internal static void FillConstants(ref RtFrameConstants g)
        {
            // The character bit of the sun mask is decided in one place, RtDynamic.SunSeesCharacters (Sun apply mode 2 +
            // "Characters in sun shadows", or "Debug: show proxies").
            uint sun = SunMask;
            if (RtDynamic.SunSeesCharacters) sun |= RtNative.MaskCharacter;
            bool inSun = RtFoliageConfig.LeavesInSunShadows != null && RtFoliageConfig.LeavesInSunShadows.Value;
            sun = SunWordLeaves(SunWord(sun, RtConfig.SunSkipsCullingLayer == null || RtConfig.SunSkipsCullingLayer.Value), inSun);
            g.masks.x = sun; g.masks.y = GiMask; g.masks.z = AoMask; g.masks.w = LampMask;
            uint local = LocalBits(RtHost.NativeSkin); g.masks.y |= local; g.masks.z |= local; g.masks.w |= local;   // skinned characters
            int fir = RtFoliageConfig.FoliageInRays != null ? RtFoliageConfig.FoliageInRays.Value : 1;
            g.ray.x = RayFlags(fir, inSun);   // ray.y is written by RtGlass
            g.ray.z = RtFoliageConfig.LeafRayTest != null ? (uint)RtFoliageConfig.LeafRayTest.Value & 0xFFFFu : 0u;   // RT_FO_* in Rays.hlsli (0 = normal)
            float range = RtFoliageConfig.GiLeafRange != null ? RtFoliageConfig.GiLeafRange.Value : 0f;
            _bits.F = range > 0f ? range : 0f; g.ray.w = _bits.U;                                             // GI leaf range as float bits
            float scale = RtFoliageConfig.LeafOpacityScale != null ? RtFoliageConfig.LeafOpacityScale.Value : 1f;
            float dist = RtFoliageConfig.LeafDistance != null ? RtFoliageConfig.LeafDistance.Value : 0f;
            g.foliage = new Vector4(scale, OpacityMin, OpacityMax, dist > 0f ? dist : 0f);
            RtGlass.FillConstants(ref g);   // gRay.y and the glass bit of the GI / lamp masks
        }
    }
}
