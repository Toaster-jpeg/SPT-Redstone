// RtScene.Spec.cs - the scene read's hooks for the material spec table (1.4, RtSpec.cs; mirrors RtScene.Glow.cs):
// SpecRow gets every material row the read builds with its albedo slot (local row = index in the read's material list),
// SpecRowsAdded the first global row RtSceneAddMaterials returned (-1 = no rows): RtSpec sends the rows then (before
// RtSceneCommit, so native builds the table with the scene). The partial method declarations are in RtScene.cs.
namespace ToastRT
{
    internal static partial class RtScene
    {
        static partial void SpecRow(int localRow, int slot) => RtSpec.OnRow(localRow, slot);
        static partial void SpecRowsAdded(int firstRow) => RtSpec.OnRowsAdded(firstRow);
    }
}
