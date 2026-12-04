// Order guard for our G-buffer input copy (E1, "SPT-Redstone RT inputs" / "... scope inputs") inside the camera's
// BeforeLighting event. The game edits the G-buffer in that event after the G-buffer pass: its deferred decal renderer
// ("Deferred decals Static" / "Deferred decals Dynamic": blood, bullet holes into GB0/1/2 + RT3) and AmbientLight's
// "Stencil Shadow" (GB0 -> the indoor mask). Both add their buffers lazily, the first time a camera culls, and the decal
// renderer adds them again for a camera it has forgotten. A buffer added after ours would run after our copy, and ray tracing
// would read a G-buffer without this frame's decals. Measured order on Customs: ours last.
// The guard re-reads the event's buffer list when the camera's buffer count changes (and every 300 frames, for a swap that
// keeps the count) and, if a writer runs after our copy, takes our buffer off and adds it again (it then runs last). Buffers
// are matched by name: Camera.GetCommandBuffers returns new managed wrappers, never the CommandBuffer object we added
// (a reference test never finds ours: "ours -1" in every 1.2 / 1.3 log of the previous once-per-raid order line).
// One log line per camera component: "order OK" once, "order fixed" on every fix (at most 20).
// GetCommandBuffers allocates: only on a check, never on a steady frame.
using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace ToastRT
{
    internal static class RtBufferOrder
    {
        /// <summary>The game's BeforeLighting buffers that write the G-buffer (or read it into a mask) and must run before our copy.</summary>
        internal static readonly string[] BeforeLightingWriters = { "Deferred decals Static", "Deferred decals Dynamic", "Stencil Shadow" };

        /// <summary>Result of <see cref="Check"/>: our buffer is not in the list.</summary>
        internal const int Missing = -2;
        /// <summary>Result of <see cref="Check"/>: every writer in the list runs before ours.</summary>
        internal const int InOrder = -1;

        /// <summary>Pure order test on one event's buffer names (in run order). Returns <see cref="Missing"/> when no buffer is
        /// named <paramref name="ours"/>, <see cref="InOrder"/> when every buffer named in <paramref name="mustPrecede"/> runs
        /// before the first buffer named <paramref name="ours"/> (writers that are absent do not count), otherwise the index of the
        /// LAST writer that runs after ours. Null names and a null list are tolerated (Missing).</summary>
        internal static int Check(string[] names, string ours, string[] mustPrecede)
        {
            if (names == null || ours == null) return Missing;
            int at = -1;
            for (int i = 0; i < names.Length; i++)
                if (names[i] == ours) { at = i; break; }
            if (at < 0) return Missing;
            int late = InOrder;
            if (mustPrecede == null) return late;
            for (int i = at + 1; i < names.Length; i++)
            {
                string n = names[i];
                if (n == null) continue;
                for (int k = 0; k < mustPrecede.Length; k++)
                    if (n == mustPrecede[k]) { late = i; break; }
            }
            return late;
        }

        /// <summary>The writers of <paramref name="mustPrecede"/> present in <paramref name="names"/>, with their index, for the
        /// log line ("Deferred decals Static 2, Stencil Shadow 5"); "none" when the list has none of them.</summary>
        internal static string Present(string[] names, string[] mustPrecede)
        {
            if (names == null || mustPrecede == null) return "none";
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < names.Length; i++)
            {
                if (names[i] == null || Array.IndexOf(mustPrecede, names[i]) < 0) continue;
                if (sb.Length > 0) sb.Append(", ");
                sb.Append(names[i]).Append(' ').Append(i);
            }
            return sb.Length > 0 ? sb.ToString() : "none";
        }
    }

    /// <summary>Per-camera state of the BeforeLighting order guard (one per RtCamera / RtScopeCamera). Main thread.</summary>
    internal sealed class RtInputOrderGuard
    {
        private const int RecheckFrames = 300, MaxFixLines = 20;
        private readonly string _tag;
        private int _count = -1, _frame;
        private bool _okLogged;
        private int _fixLines;

        internal RtInputOrderGuard(string logTag) { _tag = logTag; }

        /// <summary>Check again at the next <see cref="Ensure"/> (call after attaching or detaching our buffers).</summary>
        internal void Invalidate() { _count = -1; }

        /// <summary>Keeps <paramref name="ours"/> after the game's G-buffer writers in BeforeLighting. Cheap unless the camera's
        /// buffer count changed or 300 frames passed. Call after our buffer is attached.</summary>
        internal void Ensure(Camera cam, CommandBuffer ours)
        {
            if (cam == null || ours == null) return;
            int count = cam.commandBufferCount;
            int now = Time.frameCount;
            if (count == _count && now - _frame < RecheckFrames) return;
            _count = count; _frame = now;

            string name = ours.name;
            string[] names = Names(cam);
            int late = RtBufferOrder.Check(names, name, RtBufferOrder.BeforeLightingWriters);
            if (late == RtBufferOrder.Missing) return;   // not attached this frame (paused, a skipped submit)
            if (late == RtBufferOrder.InOrder)
            {
                if (!_okLogged)
                {
                    _okLogged = true;
                    RtModule.Log(_tag + " BeforeLighting order OK: \"" + name + "\" after " + RtBufferOrder.Present(names, RtBufferOrder.BeforeLightingWriters)
                                 + " (" + names.Length + " buffers)");
                }
                return;
            }
            string writer = names[late];
            cam.RemoveCommandBuffer(CameraEvent.BeforeLighting, ours);
            cam.AddCommandBuffer(CameraEvent.BeforeLighting, ours);   // appended: runs last
            names = Names(cam);
            int after = RtBufferOrder.Check(names, name, RtBufferOrder.BeforeLightingWriters);
            _count = cam.commandBufferCount;
            if (_fixLines < MaxFixLines)
            {
                _fixLines++;
                RtModule.Log(_tag + " BeforeLighting order fixed: \"" + writer + "\" ran after \"" + name + "\"; ours re-added "
                             + (after == RtBufferOrder.InOrder ? "and now runs after " + RtBufferOrder.Present(names, RtBufferOrder.BeforeLightingWriters)
                                                               : "but a writer still follows it (index " + after + ")")
                             + (_fixLines == MaxFixLines ? " (further fixes not logged)" : ""));
            }
        }

        private static string[] Names(Camera cam)
        {
            CommandBuffer[] all = cam.GetCommandBuffers(CameraEvent.BeforeLighting);
            var names = new string[all.Length];
            for (int i = 0; i < all.Length; i++) names[i] = all[i] != null ? all[i].name : null;
            return names;
        }
    }
}
