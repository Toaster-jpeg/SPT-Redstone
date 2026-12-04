// RenderScale: one event for "the game's render size changed" (since 1.4).
// Raised by RatioSteps.ApplySwitchPostfix (ModePatches.cs): a Harmony postfix on SSAAImpl.ApplySwitch, which the game
// runs in SSAAImpl.OnPostRender right after it changed camera.rect (UPSCALE), its own RT (DOWNSCALE) or neither (NOSCALE), and
// just before RenderTexturesAreChanged. The size is SSAAImpl.GetInputWidth/Height = the size the next frame
// renders at. A ratio change, a screen-resolution change and the smooth ratio steps (applied in the same postfix chain) all pass
// here; the game's own second re-apply of an unchanged size raises nothing (same size). Subscribers: RtFrame (RT prewarm) and
// FsrBackend (FSR prewarm); they run inside the FPS camera's OnPostRender, before the next frame is recorded. Main thread only.
using System;

namespace Redstone.Fsr
{
    internal static class RenderScale
    {
        /// (render width, render height) after a change. A handler that throws is logged once and does not stop the others.
        internal static event Action<int, int> Changed;

        /// The last size raised (0 x 0 = none yet).
        internal static int Width { get; private set; }
        internal static int Height { get; private set; }

        /// Called by RatioSteps after every SSAAImpl.ApplySwitch (same size again = no event).
        internal static void Raise(int width, int height)
        {
            if (width == Width && height == Height) return;
            Width = width; Height = height;
            Action<int, int> h = Changed;
            if (h == null) return;
            foreach (Delegate d in h.GetInvocationList())
            {
                try { ((Action<int, int>)d)(width, height); }
                catch (Exception e)
                {
                    if (!_warned) { _warned = true; Plugin.Log.LogWarning("[fsr] render size handler failed: " + e.GetType().Name + ": " + e.Message); }
                }
            }
        }
        private static bool _warned;
    }
}
