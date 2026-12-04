// The ray tracing lines of the host overlay (src/Host/Overlay.cs). The fields are written by RtHost.Tick (Stats and LastPoll
// 4 times per second, Provider, State, Vram) and RtScene (Scene); Append formats them into the overlay text at the overlay's
// own cadence (4 times per second while shown). No module logic here.
// Lines: state (module, A/B, native status, frame state, provider, sun lit/unlit and SH ok/zero from RtDiag, "clouds" while the
// cloud cookie is fed (1.4), render size),
// GPU ms per stage (last / 60-frame mean, 3 frames late), D3D11 waits and render-thread ms, VRAM used / budget with scene /
// RR / textures / build-peak MB, scene counts and build time.
using System.Globalization;
using System.Text;

namespace ToastRT
{
    internal static class RtOverlayInfo
    {
        internal static string State = "", Provider = "", Scene = "", Vram = "";
        internal static string Preset = "";   // written by RtPresets (e.g. "Medium", "High (next raid)"); empty = no overlay line
        internal static RtStats Stats;
        internal static float LastPoll;

        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        // RT_STAGE_* order (ToastRT.h)
        private static readonly string[] GpuStage = { "prepare", "sun trace", "RR sun", "sun apply", "GI trace", "RR GI", "composite" };
        private const int StageTotal = 7, CopyIn = 8, WaitSun = 9, WaitEnd = 10, SceneUpdate = RtNative.StageSceneUpdate;

        /// <summary>Appends the RT lines (each ends with '\n'). status = the host's "RT: 0. Module > Status" text.</summary>
        internal static void Append(StringBuilder sb, string status)
        {
            sb.Append("RT: ");
            bool active = status != null && status.StartsWith("active", System.StringComparison.Ordinal);
            if (!active)
            {
                sb.Append(string.IsNullOrEmpty(status) ? "not started" : Redstone.OverlayText.Compact(status, 110)).Append('\n');
                return;
            }
            if (RtModule.Faulted) sb.Append("off (error, see log)");
            else if (!RtModule.Up) sb.Append("off: ").Append(Redstone.OverlayText.Compact(RtHost.StatusText, 90));
            else if (!RtModule.AbActive) sb.Append("off (compare key: game lighting)");
            else sb.Append(RtHost.Healthy ? "on" : "waiting (status " + RtHost.Status.ToString(Inv) + ")");
            if (!string.IsNullOrEmpty(State)) sb.Append(" · ").Append(Redstone.OverlayText.Compact(State, 60));
            if (!string.IsNullOrEmpty(Provider)) sb.Append(" · ").Append(Provider);
            if (RtFrame.Drawing && RtDiag.SunWord.Length > 0) sb.Append(" · ").Append(RtDiag.SunWord).Append(" · ").Append(RtDiag.ShWord);
            if (RtFrame.Drawing && RtClouds.Active) sb.Append(" · clouds");   // 1.4: the cloud cookie reaches the ray-traced sun
            if (Stats.width > 0) sb.Append(" · ").Append(Stats.width.ToString(Inv)).Append('x').Append(Stats.height.ToString(Inv));
            if (RtConfig.DebugView != null && RtConfig.DebugView.Value > 0) sb.Append(" · debug view ").Append(RtConfig.DebugView.Value.ToString(Inv));
            if (RtConfig.ToggleKey != null) sb.Append(" · compare ").Append(RtConfig.ToggleKey.Value.ToString());
            sb.Append('\n');

            float[] last = Stats.gpuMs, avg = Stats.gpuMsAvg;
            if (last == null || avg == null || last.Length < WaitEnd + 1 || avg.Length < WaitEnd + 1)
            {
                sb.Append("     no GPU timings yet\n");
            }
            else
            {
                sb.Append("     GPU ms last/avg:");
                for (int i = 0; i < GpuStage.Length; i++) { sb.Append(i == 0 ? " " : " · ").Append(GpuStage[i]).Append(' '); Ms(sb, last[i], avg[i]); }
                if (last.Length > SceneUpdate && avg[SceneUpdate] >= 0f) { sb.Append(" · scene update "); Ms(sb, last[SceneUpdate], avg[SceneUpdate]); }
                if (last.Length > RtNative.StageRrRefl && avg[RtNative.StageTraceRefl] >= 0f) { sb.Append(" · refl trace "); Ms(sb, last[RtNative.StageTraceRefl], avg[RtNative.StageTraceRefl]); }
                if (last.Length > RtNative.StageRrRefl && avg[RtNative.StageRrRefl] >= 0f) { sb.Append(" · RR refl "); Ms(sb, last[RtNative.StageRrRefl], avg[RtNative.StageRrRefl]); }      // only in the reflection mode that denoises separately
                if (last.Length > RtNative.StageDirect && avg[RtNative.StageDirect] >= 0f)   // only with a DLL that traces them in their own pass
                {
                    sb.Append(" · light shadows "); Ms(sb, last[RtNative.StageDirect], avg[RtNative.StageDirect]);
                    if (RtAreaShadows.RecordCount > 0) sb.Append(" (incl. ").Append(RtAreaShadows.RecordCount.ToString(Inv)).Append(" area panels)");   // timed inside this stage
                }
                if (last.Length > RtNative.StageTraceShafts && avg[RtNative.StageTraceShafts] >= 0f) { sb.Append(RtHost.NativeSunShafts ? " · light shafts (lamps + sun) " : " · light shafts "); Ms(sb, last[RtNative.StageTraceShafts], avg[RtNative.StageTraceShafts]); }   // only on frames with shaft rows
                sb.Append(" · total "); Ms(sb, last[StageTotal], avg[StageTotal]);
                sb.Append("\n     D3D11 waits: copy-in "); Ms(sb, last[CopyIn], avg[CopyIn]);
                sb.Append(" · sun "); Ms(sb, last[WaitSun], avg[WaitSun]);
                sb.Append(" · end "); Ms(sb, last[WaitEnd], avg[WaitEnd]);
                sb.Append(" · render thread ").Append(Stats.renderThreadMs.ToString("F2", Inv)).Append(" ms · frames ").Append(Stats.framesRendered.ToString(Inv)).Append('\n');
            }

            sb.Append("     VRAM ");
            if (Stats.vramBudgetMB > 0)
            {
                sb.Append(Stats.vramUsedMB.ToString("F0", Inv)).Append(" / ").Append(Stats.vramBudgetMB.ToString("F0", Inv)).Append(" MB");
                if (Stats.vramUsedMB > Stats.vramBudgetMB) sb.Append(" OVER BUDGET");
            }
            else sb.Append("-");
            sb.Append(" · RT: scene ").Append(Stats.sceneMB.ToString("F0", Inv)).Append(" · RR ").Append(Stats.rrMB.ToString("F0", Inv))
              .Append(" · textures ").Append(Stats.texturesMB.ToString("F0", Inv)).Append(" · build peak ").Append(Stats.peakBuildMB.ToString("F0", Inv)).Append(" MB");
            if (!string.IsNullOrEmpty(Vram)) sb.Append(" · ").Append(Redstone.OverlayText.Compact(Vram, 60));
            sb.Append('\n');

            sb.Append("     scene: ");
            string map = RtScene.Map;
            if (!string.IsNullOrEmpty(map)) sb.Append(map).Append(' ');
            sb.Append(SceneWord(RtScene.State));
            if (Stats.sceneInstances > 0)
                sb.Append(" · ").Append(Stats.sceneInstances.ToString(Inv)).Append(" instances · ").Append(Stats.sceneBlas.ToString(Inv)).Append(" BLAS · ")
                  .Append((Stats.sceneTriangles / 1e6).ToString("F1", Inv)).Append(" M triangles · ").Append(Stats.sceneSkipped.ToString(Inv)).Append(" skipped");
            if (Stats.sceneBuildMs > 0) sb.Append(" · built in ").Append((Stats.sceneBuildMs / 1000f).ToString("F1", Inv)).Append(" s");
            string sum = !string.IsNullOrEmpty(RtScene.Summary) ? RtScene.Summary : Scene;
            if (!string.IsNullOrEmpty(sum)) sb.Append(" · ").Append(Redstone.OverlayText.Compact(sum, 80));
            sb.Append('\n');
            if (RtHideout.InHideout) sb.Append("     hideout: ").Append(RtHideout.OverlayText()).Append('\n');   // hideout
            string scope = RtScope.OverlayLine();   // ray tracing in scopes (only with a DLL that has "scope-view"); stats polled 4 times per second
            if (scope != null) sb.Append(scope);
        }

        // ---- FSR 4 upscaling (feature "fsr-upscale"): written 4 times per second by Redstone.Fsr.FsrBackend from RtFsrGetStats;
        // FsrGpuText is the FSR overlay's cost line (Redstone.Fsr.Status), RtDiag adds fsr_gpu=<dispatch>/<span> to [stats].
        internal static bool FsrRunning;   // FSR 4 rendered within the last 30 frames
        internal static float FsrDispatchMs = -1f, FsrSpanMs = -1f, FsrCopyInMs = -1f, FsrCpuMs = -1f;

        internal static string FsrGpuText() =>
            "FSR GPU: dispatch " + FsrMs(FsrDispatchMs) + ", span " + FsrMs(FsrSpanMs) + ", copy-in " + FsrMs(FsrCopyInMs) + ", CPU " + FsrMs(FsrCpuMs);

        internal static string FsrMs(float ms) => ms < 0f ? "-" : ms.ToString("F2", Inv) + " ms";
        // ---- end FSR 4 upscaling

        private static void Ms(StringBuilder sb, float last, float avg)
        {
            if (last < 0f && avg < 0f) { sb.Append('-'); return; }
            sb.Append(last < 0f ? "-" : last.ToString("F2", Inv)).Append('/').Append(avg < 0f ? "-" : avg.ToString("F2", Inv));
        }

        internal static string SceneWord(int state)
        {
            switch (state)
            {
                case RtNative.SceneNone: return "none";
                case RtNative.ScenePending: return "pending";
                case RtNative.SceneBuilding: return "building";
                case RtNative.SceneReady: return "ready";
                case RtNative.SceneFailed: return "failed (no ray tracing this raid)";
                default: return "state " + state.ToString(Inv);
            }
        }
    }
}
