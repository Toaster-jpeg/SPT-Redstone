// RtScene.Glow.cs - the scene read's hooks for glowing surfaces (RtGlow): emissive materials of every renderer the read visits,
// material rows of their own for renderers whose emission the game drives at run time (switches, flicker), and the global
// material row of each emissive submesh (the row the rays read: the index RtSceneAddMaterials returned + the offset).
using UnityEngine;

namespace ToastRT
{
    internal static partial class RtScene
    {
        static partial void GlowBeginRead() => RtGlow.BeginRead();
        static partial void GlowConsider(MeshRenderer r, ref int glow) => glow = RtGlow.Consider(r);
        static partial void GlowRun(MeshRenderer r, int run, bool unique) => RtGlow.OnRun(r, run, unique);
        static partial void GlowRow(int localRow, int slot, int run, uint subFlags) => RtGlow.OnRow(localRow, slot, run, subFlags);
        static partial void GlowRowsAdded(int firstRow) => RtGlow.OnRowsAdded(firstRow);
    }
}
