// The two Harmony hooks that feed the FSR 4 frame path (installed by Plugin.InstallPatches):
//   FsrRenderHook           prefix on SSAAImpl.TryRenderFSR3   each frame the game would upscale with its FSR 3: FsrFrame.Upscale,
//                                                              and the game's FSR 3 is skipped when FSR 4 took the frame
//   AfterTransparentSource  postfix on SSAAImpl.SetAfterTransparentRT   remembers the colour-after-transparents texture per SSAAImpl
// Harmony matches hook parameters to the patched method by name, so the prefix uses the game's own parameter names; their order
// is free. check/FSR/Program.cs checks the names against the game's assembly.
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace Redstone.Fsr
{
    internal static class FsrRenderHook
    {
        private static bool _comparingBefore;            // the last call left the frame to the game for the Compare key
        private static SSAAImpl _camOwner;               // GetComponent only when the SSAAImpl changes
        private static Camera _cam;

        internal static bool Prefix(SSAAImpl __instance, RenderTexture destination, RenderTexture source,
                                    CommandBuffer externalCommandBuffer, bool __runOriginal, ref bool __result)
        {
            // An earlier prefix already took this frame: leave it and its result alone.
            if (!__runOriginal) return false;

            if (Status.Comparing)
            {
                _comparingBefore = true;
                return true;
            }
            if (!FsrSettings.Enabled.Value || !Availability.Fsr4MayRun) return true;

            if (_comparingBefore)
            {
                // back from the game's FSR 3: the history FSR 4 kept is from before the switch
                _comparingBefore = false;
                FsrFrame.RequestHistoryReset = true;
            }
            if (!ReferenceEquals(__instance, _camOwner))
            {
                _camOwner = __instance;
                _cam = __instance != null ? __instance.GetComponent<Camera>() : null;
                FsrFrame.NoteCamera(_cam);
                if (FsrFrame.StereoActive) return true;   // VR: the game's own upscaling
            }
            // the same test the game gives its own FSR 3 (a lower reactive threshold while an optic is visible); the lens also gets
            // the scope picture motion (1.4 LensMotion)
            Renderer lens = __instance.OpticLensRenderer, collimator = __instance.CollimatorRenderer;
            bool optic = lens != null || collimator != null;
            RenderTexture afterTransparent = AfterTransparentSource.For(__instance);

            long hitch = ToastRT.RtHitch.Begin();   // 1.4: the main FSR frame counts in the [stats] plugin means
            bool up = FsrFrame.Upscale(_cam, source, destination, externalCommandBuffer, optic, afterTransparent, lens);
            ToastRT.RtHitch.End(hitch, "fsr.frame");
            if (!up) return true;
            __result = true;                     // the frame is upscaled: the game's FSR 3 is skipped
            Modes.CheckRendered(__instance, source.width, destination.width);
            return false;
        }
    }

    /// The game passes this texture only to an FSR 3 wrapper that already exists; while FSR 4 renders there is none, so it is
    /// kept here. Null means "camera target".
    internal static class AfterTransparentSource
    {
        private sealed class Entry
        {
            internal SSAAImpl Owner;
            internal RenderTexture Tex;
        }

        private static readonly List<Entry> _entries = new List<Entry>(4);

        internal static void Postfix(SSAAImpl __instance, RenderTexture source)
        {
            if (ReferenceEquals(__instance, null)) return;
            Entry e = Find(__instance);
            if (e == null)
            {
                // a new SSAAImpl: drop the ones Unity has destroyed first, so the list stays as long as the live cameras
                for (int i = _entries.Count - 1; i >= 0; i--)
                    if (_entries[i].Owner == null) _entries.RemoveAt(i);
                e = new Entry { Owner = __instance };
                _entries.Add(e);
            }
            e.Tex = source;
        }

        internal static RenderTexture For(SSAAImpl impl)
        {
            Entry e = Find(impl);
            if (e == null || e.Tex == null) return null;   // never stored, or the texture was destroyed
            return e.Tex;
        }

        private static Entry Find(SSAAImpl impl)
        {
            for (int i = 0; i < _entries.Count; i++)
                if (ReferenceEquals(_entries[i].Owner, impl)) return _entries[i];
            return null;
        }
    }
}
