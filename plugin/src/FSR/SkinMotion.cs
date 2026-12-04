// SkinMotion: character motion vectors from our skinned BLAS (since 1.4).
// Native (feature "skin-motion"): with RT_FF_SKIN_MOTION in the prewarm and frame flags and RT_EXT_SKIN_MOTION in the frame
// extension block, ToastRT.dll writes RT_SHARED_SKIN_MOTION (R16G16_FLOAT, render size) in the scene update of every main
// frame: the UV motion (current - previous, the game's sign) of every pixel that shows a skinned character, and "none"
// = (65504, 65504) (any |value| >= 1000; shaders/SkinMotion.hlsli RT_SKM_NONE) everywhere else. Debug view 38 shows it.
//
// Setting: "FSR: 3. Advanced > Character motion from ray tracing" (FsrSettings.CharacterMotionRt), default on since 1.4.0.
// It takes effect at the next prewarm (raid load / render size change): the texture is created only there.
//
// Hooks:
//   FrameFlags()  RtConfig.FrameFlags() ORs it in: RT_FF_SKIN_MOTION while on; also sets / clears the
//                 RT_EXT_SKIN_MOTION bit of RtFrameExt for the frames submitted after it.
//   Apply(cb, motion, w, h)  FsrFrame calls it in the FSR command buffer before the dispatch, with the owned motion
//                 RT (the game's motion copy, RGHalf, render size). Returns true when it changed that texture.
//                 Always false: the merge is native. ToastRT's Fsr.cpp calls Skin.cpp's merge (g_skinMotionMerge) on its D3D12
//                 copy of this texture before the upscale dispatch and copies the merged motion back into it afterwards, so
//                 frame generation reads it too. That runs only with FSR on ToastRT's own device (FsrBackend.DeviceModeNow selects the
//                 shared device while the setting is on) and only on frames where the motion pass had values.
// Main thread only; no allocation per frame.
using ToastRT;
using UnityEngine;
using UnityEngine.Rendering;

namespace Redstone.Fsr
{
    internal static class SkinMotion
    {
        private static bool _applyLogged;

        /// True when the DLL has the pass (feature word "skin-motion").
        internal static bool Available => RtHost.HasNativeFeature(RtNative.FeatureSkinMotion);

        /// The setting and the feature together.
        internal static bool On => FsrSettings.CharacterMotionRtOn && Available;

        /// Pure rule (offline-testable): the frame / prewarm flag for a setting and a feature state.
        internal static uint FlagsFor(bool setting, bool feature) => setting && feature ? RtNative.FfSkinMotion : 0u;

        /// RtConfig.FrameFlags() term: RT_FF_SKIN_MOTION while on. Keeps RT_EXT_SKIN_MOTION in step for the next RtFrameExt.Submit.
        internal static uint FrameFlags()
        {
            uint f = FlagsFor(FsrSettings.CharacterMotionRtOn, Available);
            RtFrameExt.Set(RtNative.ExtSkinMotion, f != 0u);
            return f;
        }

        /// Called by FsrFrame in the FSR command buffer before the dispatch with the owned motion RT. No-op: the merge is native (header).
        internal static bool Apply(CommandBuffer cb, RenderTargetIdentifier motion, int w, int h)
        {
            if (cb == null || w <= 0 || h <= 0 || !On) return false;
            if (!_applyLogged)
            {
                _applyLogged = true;
                Plugin.Log.LogInfo("[fsr] character motion from ray tracing: on (merged natively into the FSR / FG motion when FSR runs on ToastRT's device; debug view 38)");
            }
            return false;
        }
    }
}
