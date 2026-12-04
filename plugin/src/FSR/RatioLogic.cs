// Render-ratio rules of the FSR 4 path, kept free of Unity and game types so the offline tests (test/FsrPathTest.cs) can run them.
//
// Why a switch inside CameraManager.SetFSR3 is rewritten even before SSAA._impl exists:
//   SSAA.Switch(r) stores _nextSSRatio = r and forwards it to its SSAAImpl only when SSAA._impl is already set.
//   _impl is set in SSAA.Awake/Init and again in OnPreCull "if (_impl == null)". The raid camera's settings binding
//   (CameraManager.method_2 -> GraphicsSettingsCameraController.BindTo -> SetFSR3(Quality) -> SSAA.Switch(0.667))
//   can run while SSAA._impl is still null. The stored ratio is later re-sent by SSAA.Update as Switch(_nextSSRatio) from
//   outside SetFSR3, and such calls are deliberately left alone, so a ratio not rewritten at that first call would stick.
// Rule: a switch made inside CameraManager.SetFSR3 (or the plugin's own reapply) is rewritten whether or not SSAA._impl is
// set yet (SetFSR3 itself turns FSR 3 on just before it), so the value SSAA stores, and later re-sends, is already the
// wanted one. Calls from anywhere else (Update re-sends, Resampling, DLSS) keep their ratio.
// 1.4: smooth ratio steps, the step test key, the FSR 4 texture mip bias, the full jitter spread and the ratio-aware
// sharpness factor (pure parts; the hooks are in ModePatches.cs, offline test test/FsrbTest.cs).
using System;

namespace Redstone.Fsr
{
    internal static class RatioLogic
    {
        /// Native AA's render ratio. SSAA upscales only below 1 (at exactly 1.0 the game's FSR 3 path never runs), so it must be
        /// below 1 and still give a smaller render size at 720p and up: 720 x 0.995 = 716.4 -> 716 < 720. NameForRatio (>= 0.97)
        /// names it Native AA.
        internal const float FullResolutionRatio = 0.995f;

        // Same table as CameraManager.SetFSR3 (checked against the game by check/run.sh). mode: EFSR3Mode as int (0 = Off).
        internal static float GameRatio(int mode)
        {
            switch (mode)
            {
                case 1: return 2f / 3f;
                case 2: return 0.58823526f;
                case 3: return 0.5f;
                case 4: return 1f / 3f;
                default: return 1f;
            }
        }

        /// Ratio wanted for an FSR 3 switch: the per-scene choice, else Native AA, else the game's own ratio.
        internal static float Desired(EModeChoice choice, bool nativeAA, float gameRatio)
        {
            switch (choice)
            {
                case EModeChoice.FullResolution: return FullResolutionRatio;
                case EModeChoice.Quality: return GameRatio(1);
                case EModeChoice.Balanced: return GameRatio(2);
                case EModeChoice.Performance: return GameRatio(3);
                case EModeChoice.UltraPerformance: return GameRatio(4);
                default: return nativeAA ? FullResolutionRatio : gameRatio;
            }
        }

        /// What the SSAA.Switch prefix does with a ratio.
        /// inFsr3Switch: the call comes from CameraManager.SetFSR3 or Modes.Reapply.
        /// implFsr3: SSAA._impl.EnableFSR3, or null when SSAA._impl is not set yet (raid camera binding).
        internal static float Decide(float ratio, bool inFsr3Switch, bool? implFsr3, bool active, float desired)
        {
            if (!(ratio > 0f && ratio < 1f)) return ratio;   // native (1.0) and supersampling (>1) untouched
            if (!inFsr3Switch || !active) return ratio;      // Resampling, DLSS, SSAA.Update re-sends: untouched
            if (implFsr3 == false) return ratio;              // an impl that is not doing FSR 3
            return desired;
        }

        /// The game asks SSAAImpl.UsesFSR3Upscaler() in CameraManager.method_3 (texture mip bias) and at the start of
        /// SetFSR3(Off) (then Switch(1) + volumetric Quarter). Answer "yes" for FSR 4 only outside SetFSR3(Off): there
        /// the Switch(1) would overwrite a Resampling ratio chosen in the same Save, and the mip bias is not wanted for an
        /// upscaler that is being switched off.
        internal static bool ForceUsesFsr3(bool option, bool inFsr3OffSwitch, bool enableFsr3, bool fsr4MayRun,
                                           bool renderedRecently, bool dlss)
        {
            return option && !inFsr3OffSwitch && enableFsr3 && fsr4MayRun && renderedRecently && !dlss;
        }

        /// Mode name for an actual render ratio (render width / output width).
        internal static string NameForRatio(float r)
        {
            if (IsFullResolution(r)) return "Native AA";
            if (Near(r, GameRatio(1))) return "Quality";
            if (Near(r, GameRatio(2))) return "Balanced";
            if (Near(r, GameRatio(3))) return "Performance";
            if (Near(r, GameRatio(4))) return "Ultra Performance";
            return "custom ratio " + r.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture);
        }

        /// A render ratio (render width / output width) that counts as Native AA.
        internal static bool IsFullResolution(float r) => r >= 0.97f;

        /// Actual render ratio differs from the wanted one by more than the rounding of the render size can explain.
        internal static bool Mismatch(float actual, float wanted) => Math.Abs(actual - wanted) > 0.015f;

        private static bool Near(float a, float b) => Math.Abs(a - b) <= 0.012f;

        // ---- 1.4 smooth ratio steps (setting "Smooth ratio steps"; RatioSteps in ModePatches.cs) --------------------------------
        // Game facts (SSAAImpl.cs): Switch(r) only stores _nextSSRation; while it differs from _currentSSRatio, RenderImage refuses
        // every upscaler (one bicubic frame without FSR 4), and OnPostRender applies it. OnPostRender also stores
        // _prevWidth/_prevHeight BEFORE ApplySwitch changes camera.rect, so with an upscale ratio the next frame still sees
        // "pixel size changed" and is a second bicubic frame (applied again, same rect). We hide the stored ratio from the frame
        // being recorded (applied in our OnPostRender postfix instead, the same moment the game would) and store the new pixel size
        // after every ApplySwitch: 0 frames without FSR 4 per step instead of 2.

        /// A switch the game is about to record a bicubic frame for: defer it to the end of this frame when the option is on, FSR 4
        /// renders, and both the applied and the new ratio upscale (0 < r < 1). Native (1.0), supersampling and DLSS-sized ratios
        /// outside that range keep the game's own path.
        internal static bool DeferSwitch(bool option, bool fsr4Rendering, float currentRatio, float newRatio)
        {
            if (!option || !fsr4Rendering) return false;
            if (!(currentRatio > 0f && currentRatio < 1f) || !(newRatio > 0f && newRatio < 1f)) return false;
            return Math.Abs(newRatio - currentRatio) > 1e-6f;
        }

        /// The deferral state of one SSAAImpl, kept free of Unity so the offline test can walk it (test/FsrbTest.cs).
        internal sealed class StepState
        {
            internal object Owner;          // the SSAAImpl with a deferred ratio (null = none)
            internal float Pending = -1f;   // the ratio to apply at its next OnPostRender

            /// After every SSAA.Switch on `owner`: a new switch replaces a deferred one. Returns true when this switch is deferred
            /// (the caller then puts the impl's stored ratio back to `current`).
            internal bool AfterSwitch(object owner, float current, float next, bool option, bool fsr4Rendering)
            {
                if (ReferenceEquals(Owner, owner)) Clear();
                if (!DeferSwitch(option, fsr4Rendering, current, next)) return false;
                Owner = owner;
                Pending = next;
                return true;
            }

            /// At OnPostRender of `owner`: the ratio to apply now, or -1 (once; the state is cleared).
            internal float TakeAtPostRender(object owner)
            {
                if (Owner == null || !ReferenceEquals(Owner, owner)) return -1f;
                float r = Pending;
                Clear();
                return r;
            }

            internal void Clear() { Owner = null; Pending = -1f; }
        }

        // ---- 1.4 step test key ("Test: step render ratio"): one press = three steps, about 1 s apart -------------------------------
        /// Render ratios (render / output) of one press: 1.6x and 1.7x upscaling, then back to the ratio the setting wants.
        internal static float[] StepSequence(float wanted) => new[] { 1f / 1.6f, 1f / 1.7f, wanted };

        /// Median of the first n values (n > 0; the array is not changed). 0 for n <= 0.
        internal static float Median(float[] v, int n)
        {
            if (v == null || n <= 0) return 0f;
            n = Math.Min(n, v.Length);
            var c = new float[n];
            Array.Copy(v, c, n);
            Array.Sort(c);
            return (n & 1) == 1 ? c[n / 2] : 0.5f * (c[n / 2 - 1] + c[n / 2]);
        }

        /// The "[fsr] step n" log line of the step test (frame ms after the step, the hitch over the median before, the frames the
        /// game rendered without FSR 4 between the request and the first frame at the new size).
        internal static string StepLine(int n, float from, float to, int fromW, int fromH, int toW, int toH, bool smooth,
                                        int framesWithoutFsr, float[] after, int afterN, float medianBefore)
        {
            var ci = System.Globalization.CultureInfo.InvariantCulture;
            var sb = new System.Text.StringBuilder(200);
            sb.Append("[fsr] step ").Append(n).Append(": render ratio ").Append(from.ToString("0.000", ci)).Append(" -> ").Append(to.ToString("0.000", ci))
              .Append(" (").Append(fromW).Append('x').Append(fromH).Append(" -> ").Append(toW).Append('x').Append(toH)
              .Append("; smooth ratio steps ").Append(smooth ? "on" : "off").Append("): frames without FSR 4: ").Append(framesWithoutFsr)
              .Append("; frame ms after the step");
            float max = 0f;
            for (int i = 0; i < afterN; i++)
            {
                sb.Append(i == 0 ? " " : " / ").Append(after[i].ToString("0.0", ci));
                if (after[i] > max) max = after[i];
            }
            if (afterN == 0) sb.Append(" (none measured)");
            sb.Append(" (max ").Append(max.ToString("0.0", ci)).Append(" = ").Append((max - medianBefore >= 0 ? "+" : ""))
              .Append((max - medianBefore).ToString("0.0", ci)).Append(" over the median ").Append(medianBefore.ToString("0.0", ci)).Append(" before)");
            return sb.ToString();
        }

        // ---- 1.4 texture mip bias for FSR 4 (setting "Texture sharpness for FSR (mip bias)") -------------------------------------
        // Game fact, read from the shaders (programs of Decal/Ultra Deferred Decal Of God 3000 and
        // p0/Cutout/Bumped Diffuse, DEFERRED pass): the variants with keyword TAA sample their textures with a fixed bias -1
        // (sample_b ..., l(-1.0)); the variants with keyword DLSS bind $Globals._DLSSParams and use its x as the bias
        // (sample_b ..., cb0[n].x). The game sets DLSS + _DLSSParams = (log2(ratio) - 1, 1, 2, 3) only for DLSS
        // (CameraManager.SetAntiAliasing; PostProcessLayer.OnPreCull picks the keyword); every FSR mode gets TAA = -1.

        /// AMD's recommended texture bias for an upscaler, log2(render / output) - 1, as the game computes it for DLSS:
        /// Quality (1.5x) -1.585, Balanced -1.766, Performance -2.0, Ultra Performance -2.585, Native AA about -1.007.
        /// Invalid sizes give the TAA variants' fixed -1; the result is kept in [-4, 0].
        internal static float MipBias(int renderWidth, int outputWidth)
        {
            if (renderWidth <= 0 || outputWidth <= 0) return -1f;
            double b = Math.Log((double)renderWidth / outputWidth, 2.0) - 1.0;
            return (float)(b < -4.0 ? -4.0 : b > 0.0 ? 0.0 : b);
        }

        /// The DLSS keyword (with our _DLSSParams) replaces TAA for the main camera's draws: option on, FSR 4 took this frame, the
        /// game had picked TAA (not DLSS, not TAA off).
        internal static bool MipBiasWanted(bool option, bool fsr4ThisFrame, bool taaKeyword, bool dlssKeyword, bool mainCamera)
            => option && fsr4ThisFrame && taaKeyword && !dlssKeyword && mainCamera;

        // ---- 1.4 full jitter spread (setting "Full jitter spread") ----------------------------------------------------------------
        /// PPv2 TemporalAntialiasing.jitterSpread default: offsets within +-0.375 px.
        internal const float GameJitterSpread = 0.75f;
        /// AMD's assumption: offsets cover the whole pixel, +-0.5 px.
        internal const float FullJitterSpread = 1f;

        /// Spread 1.0 on the main camera's TAA while FSR 4 renders (not while Compare shows the game's FSR 3).
        internal static bool FullSpreadWanted(bool option, bool fsr4Rendering, bool comparing) => option && fsr4Rendering && !comparing;

        // ---- 1.4 ratio-aware sharpness (FsrRules.EffectiveSharpnessAt) ---------------------------------------------------------------
        /// Share of the default sharpness at an upscale factor (output / render): 0 at Native AA (factor < 1.031, the same test as
        /// IsFullResolution), rising to 1 at 1.5x (Quality) and above: min(1, (factor - 1) / 0.5). Unknown (<= 0) gives 1.
        internal static float SharpnessRatioFactor(float upscale)
        {
            if (!(upscale > 0f)) return 1f;
            if (IsFullResolution(1f / upscale)) return 0f;
            float f = (upscale - 1f) / 0.5f;
            return f < 0f ? 0f : f > 1f ? 1f : f;
        }
    }
}
