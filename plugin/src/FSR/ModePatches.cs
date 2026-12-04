// Mode and guard hooks of the FSR module (Harmony), all SPT-Redstone's own:
//   SwitchPatch          SSAA.Switch(float)                                    prefix   (Native AA ratio and per-scene modes)
//                                                                              postfix  (1.4: smooth ratio steps, RatioSteps)
//   SetFsr3Patch         EFT.CameraControl.CameraManager.SetFSR3(EFSR3Mode)    prefix + finalizer (observe the game's mode)
//   EnableFsr3Guard      SSAAImpl.set_EnableFSR3(bool)                         prefix   (repair of a null call)
//   UsesFsr3Patch        SSAAImpl.UsesFSR3Upscaler()                           postfix  (texture mip bias while FSR 4 upscales)
//   RatioSteps (1.4)     SSAAImpl.ApplySwitch()                                postfix  (RenderScale.Changed)
//                        SSAAImpl.OnPostRender()                               postfix  (deferred ratio applied)
//   FsrLookPatches (1.4) PostProcessLayer.OnPreCull()                          prefix   (full jitter spread)
//                                                                              postfix  (FSR 4 texture mip bias)
// plus SceneKind and Modes (per-scene modes, Native AA, the rendered-ratio safety net) and ScaleTest (step test key).
// Installed by Plugin.InstallPatches. The render hook and the after-transparency source are in FsrHooks.cs; the scope FSR hook
// (1.4) is in ScopeFsr.cs.
using System;
using System.Reflection;
using Comfort.Common;
using EFT;
using EFT.CameraControl;
using EFT.Settings;
using EFT.Settings.Graphics;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering.PostProcessing;

namespace Redstone.Fsr
{
    // Native AA and the per-scene modes. Game fact: SSAA only upscales while the render ratio is below 1 (SSState.UPSCALE);
    // at exactly 1.0 its FSR 3 path never runs. Native AA therefore asks for RatioLogic.FullResolutionRatio (just below 1, see there).
    // Acts only on FSR 3 switches.
    internal static class SwitchPatch
    {
        internal static SSAA SsaaOfLastSwitch;
        private static readonly AccessTools.FieldRef<SSAA, SSAAImpl> ImplRef = AccessTools.FieldRefAccess<SSAA, SSAAImpl>("_impl");

        internal static SSAAImpl ImplOf(SSAA ssaa) => ssaa != null ? ImplRef(ssaa) : null;

        internal static void Prefix(SSAA __instance, ref float superSamplingRatio)
        {
            SsaaOfLastSwitch = __instance;
            if (!(superSamplingRatio > 0f && superSamplingRatio < 1f))
                return;                                    // native (1.0) and supersampling (>1) untouched
            SSAAImpl impl = ImplRef(__instance);
            // Act only on switches issued by CameraManager.SetFSR3 or by Modes.Reapply. The game's Resampling
            // (SetSuperSampling) and DLSS switches can run while EnableFSR3 is still true (FSR 3 turned off and 0.5x/0.75x
            // chosen in one Save): those must keep their own ratio.
            // Inside SetFSR3 the switch is rewritten even while SSAA._impl is still null (raid camera binding): the stored
            // value is what SSAA.Update re-sends later. See RatioLogic.cs for the full cause.
            bool? implFsr3 = impl != null ? impl.EnableFSR3 : (bool?)null;
            float wanted = RatioLogic.Decide(superSamplingRatio, SetFsr3Patch.InFsr3Switch, implFsr3, Modes.Active,
                                             Modes.DesiredRatio(superSamplingRatio));
            if (Math.Abs(wanted - superSamplingRatio) < 0.0001f)
                return;
            if (impl == null || FsrSettings.DebugLog.Value)   // the impl-null case is always logged once
                Plugin.Log.LogInfo($"[mode] FSR 3 switch {superSamplingRatio:F3} -> {wanted:F3} ({Modes.Label()})" +
                                   (impl == null ? " (camera not initialised yet: the game re-sends this value later)" : ""));
            Modes.Modified = true;
            superSamplingRatio = wanted;
        }

        /// 1.4 smooth ratio steps: after the game's Switch stored the (possibly rewritten) ratio, RatioSteps may hide it from the
        /// frame being recorded and apply it at this frame's OnPostRender instead (no bicubic frame).
        internal static void Postfix(SSAA __instance)
        {
            try { RatioSteps.AfterSwitch(ImplRef(__instance)); }
            catch (Exception e) { RatioSteps.Broken("after Switch", e); }
        }
    }

    // Records which FSR 3 mode the game (or another mod) asked for: the base for "Follow the Graphics menu".
    internal static class SetFsr3Patch
    {
        internal static bool Known;
        internal static EFSR3Mode LastGameMode;

        internal static bool InFsr3Switch;   // true only while CameraManager.SetFSR3 or Modes.Reapply runs
        internal static bool InFsr3Off;      // ... and it is SetFSR3(Off)

        internal static void Prefix(EFSR3Mode fsr3Mode)
        {
            Known = true;
            LastGameMode = fsr3Mode;
            InFsr3Switch = true;
            InFsr3Off = fsr3Mode == EFSR3Mode.Off;
        }

        // A void finalizer runs after the original whether or not it threw, and lets an exception through unchanged.
        internal static void Finalizer()
        {
            InFsr3Switch = false;
            InFsr3Off = false;
        }
    }

    // Repair: SSAAImpl.EnableFSR3's setter is `if (_enableFSR3 && !value) _fsr3Wrapper.OnDestroy();`. While FSR 4
    // renders the FSR 3 frames the game's FSR3Wrapper is never created (TryRenderFSR3 is skipped), so turning
    // FSR 3 off, or choosing FSR 1/FSR 2 (CameraManager.SetFSR / SetFSR2 set EnableFSR3 = false), throws a
    // NullReferenceException in the setter: _enableFSR3 stays true and the rest of SetFSR3/SetFSR2 is skipped (for
    // FSR 2 its render ratio is never applied). This does exactly what the setter would do minus the null call.
    internal static class EnableFsr3Guard
    {
        private static readonly AccessTools.FieldRef<SSAAImpl, bool> EnabledRef = AccessTools.FieldRefAccess<SSAAImpl, bool>("_enableFSR3");
        private static readonly FieldInfo WrapperField = AccessTools.Field(typeof(SSAAImpl), "_fsr3Wrapper");
        private static int _acted;

        internal static bool Prefix(SSAAImpl __instance, bool value)
        {
            if (value || !EnabledRef(__instance) || WrapperField.GetValue(__instance) != null)
                return true;
            EnabledRef(__instance) = false;
            if (_acted++ < 20)
                Plugin.Log.LogInfo("[guard] FSR 3 switched off while FSR 4 was rendering (no game FSR3Wrapper exists): " +
                                   "flag cleared without the game's null call (#" + _acted + ")");
            try { FsrFrame.ReleaseContext(); } catch (Exception e) { Plugin.Log.LogWarning("[guard] invalidate failed: " + e.Message); }
            Status.Fsr4StateChanged();
            return false;
        }
    }

    // Option "Match game texture sharpening for upscaling" (default on).
    // SSAAImpl.UsesFSR3Upscaler() is `!UsesDLSSUpscaler() && _fsr3Wrapper != null && CurrentState == UPSCALE && EnableFSR3`.
    // While FSR 4 renders, the game's FSR3Wrapper never exists, so it answered false. Its only callers in the game, SPT, Fika
    // and the plugins checked (by an IL scan of their DLLs) are SSAA.UsesFSR3Upscaler, which is called only by:
    //   CameraManager.method_3: lowers the streaming mip bias by 1.5 while an upscaler runs (sharper textures);
    //   CameraManager.SetFSR3(Off): when FSR 3 was upscaling, Switch(1f) and volumetric light back to Quarter.
    // Both are exactly what the game does for its own FSR 3, so answering true while FSR 4 renders is safe.
    // True only when: option on, FSR 3 enabled, no DLSS, FSR 4 may run and rendered within the last 30 frames
    // (which implies the UPSCALE state: TryRenderFSR3 is only reached in it).
    internal static class UsesFsr3Patch
    {
        private static int _logged;

        internal static void Postfix(SSAAImpl __instance, ref bool __result)
        {
            if (__result || !FsrSettings.MatchMipBias.Value || !__instance.EnableFSR3 || SetFsr3Patch.InFsr3Off || !Availability.Fsr4MayRun)
                return;
            int last = FsrFrame.LastUpscaleFrame;
            bool recent = last >= 0 && Time.frameCount - last <= 30;
            if (!RatioLogic.ForceUsesFsr3(true, SetFsr3Patch.InFsr3Off, __instance.EnableFSR3, true, recent, __instance.UsesDLSSUpscaler()))
                return;
            __result = true;
            if (_logged++ < 3)
                Plugin.Log.LogInfo("[mip] the game asked whether FSR 3 is upscaling: answered yes (FSR 4 renders), so it uses its upscaling texture mip bias");
        }
    }

    internal enum SceneKind { Menu, Hideout, Raid }

    // Per-scene modes and Native AA. Never touches the game's saved settings: it only changes the ratio handed to
    // SSAA.Switch, and asks for one Switch when the wanted ratio for the current scene differs from the applied one.
    internal static class Modes
    {
        internal static bool Modified;   // the last FSR 3 switch was changed by us (so a restore may be needed)

        internal static bool Active => Availability.Fsr4MayRun;   // false in VR too (Fsr4MayRun checks FsrFrame.StereoActive)

        internal static SceneKind CurrentKind()
        {
            if (!Singleton<GameWorld>.Instantiated) return SceneKind.Menu;
            GameWorld gw = Singleton<GameWorld>.Instance;
            if (gw == null) return SceneKind.Menu;
            return gw is HideoutGameWorld ? SceneKind.Hideout : SceneKind.Raid;
        }

        // Same table as CameraManager.SetFSR3.
        internal static float RatioFor(EFSR3Mode m) => RatioLogic.GameRatio((int)m);

        internal static EModeChoice OverrideNow()
        {
            SceneKind k = CurrentKind();
            return k == SceneKind.Raid ? FsrSettings.ModeInRaid.Value : FsrSettings.ModeOutOfRaid.Value;
        }

        internal static EFSR3Mode GameMode()
        {
            if (SetFsr3Patch.Known) return SetFsr3Patch.LastGameMode;
            if (!Singleton<SettingsManager>.Instantiated) return EFSR3Mode.Off;
            try { return Singleton<SettingsManager>.Instance.Graphics.Settings.FSR3Mode.Value; } catch { return EFSR3Mode.Off; }
        }

        /// The ratio to use for an FSR 3 switch whose game ratio is gameRatio.
        internal static float DesiredRatio(float gameRatio) => RatioLogic.Desired(OverrideNow(), FsrSettings.FullResolution.Value, gameRatio);

        /// The ratio FSR 4 should be rendering at now (wanted for the game's current FSR 3 mode; during the step test the
        /// test's ratio, so the safety net below does not fight it).
        internal static float WantedNow() => ScaleTest.Override > 0f ? ScaleTest.Override : DesiredRatio(RatioFor(GameMode()));

        /// Label from the actual render ratio; " (raid setting)" etc. only when it matches the configured mode.
        internal static string ActualLabel(float actual)
        {
            string name = RatioLogic.NameForRatio(actual);
            if (!Active || RatioLogic.Mismatch(actual, WantedNow()))
                return name;
            EModeChoice o = OverrideNow();
            if (o != EModeChoice.FollowGraphicsMenu)
                return name + (CurrentKind() == SceneKind.Raid ? " (raid setting)" : " (hideout/menu setting)");
            return name;
        }

        // ---- Safety net: the rendered ratio must match the wanted one. Checked on every FSR 4 frame (no
        //      allocation); after 30 mismatched frames in a row it is logged loudly and fixed by one reapply on the camera
        //      that renders (from Plugin.Update, not inside the render call). At most 3 fixes per scene.
        private static int _mismatchFrames;
        internal static SSAA PendingFixFor;
        private static int _fixesThisScene;
        private static string _lastMismatchLog;

        internal static void CheckRendered(SSAAImpl impl, int renderWidth, int upscaleWidth)
        {
            if (!Active || upscaleWidth <= 0) { _mismatchFrames = 0; return; }
            float actual = renderWidth / (float)upscaleWidth;
            float wanted = WantedNow();
            if (!RatioLogic.Mismatch(actual, wanted)) { _mismatchFrames = 0; return; }
            if (++_mismatchFrames != 30) return;
            string line = $"[mode] MISMATCH: rendering {renderWidth} px wide for {upscaleWidth} (ratio {actual:F3} = {RatioLogic.NameForRatio(actual)}) " +
                          $"but the setting wants {wanted:F3} ({Label()})";
            if (_fixesThisScene >= 3)
            {
                if (line != _lastMismatchLog) Plugin.Log.LogError(line + "; 3 fixes this scene did not hold, giving up until the next scene");
                _lastMismatchLog = line;
                return;
            }
            _fixesThisScene++;
            Plugin.Log.LogWarning(line + "; re-applying (fix " + _fixesThisScene + "/3 this scene)");
            PendingFixFor = impl != null ? impl.GetComponent<SSAA>() : null;
        }

        internal static void SceneChanged() { _fixesThisScene = 0; _mismatchFrames = 0; _lastMismatchLog = null; }

        /// Human label of the mode in effect now ("Quality", "Native AA", "Balanced (raid setting)").
        internal static string Label()
        {
            EModeChoice o = OverrideNow();
            if (Active && o != EModeChoice.FollowGraphicsMenu)
                return Name(o) + (CurrentKind() == SceneKind.Raid ? " (raid setting)" : " (hideout/menu setting)");
            if (Active && FsrSettings.FullResolution.Value) return "Native AA";
            return Name(GameMode());
        }

        internal static string Name(EModeChoice c)
        {
            switch (c)
            {
                case EModeChoice.FullResolution: return "Native AA";
                case EModeChoice.UltraPerformance: return "Ultra Performance";
                case EModeChoice.FollowGraphicsMenu: return "as in the Graphics menu";
                default: return c.ToString();
            }
        }

        internal static string Name(EFSR3Mode m) => m == EFSR3Mode.UltraPerformance ? "Ultra Performance" : m.ToString();

        /// Re-run the last FSR 3 switch when the wanted ratio changed (Native AA toggle, scene change, mode entries,
        /// FSR 4 switched off). At most one Switch, so at most one FSR context rebuild.
        internal static void Reapply(string why, SSAA target = null)
        {
            SSAA ssaa = target != null ? target : SwitchPatch.SsaaOfLastSwitch;
            SSAAImpl impl = SwitchPatch.ImplOf(ssaa);
            if (ssaa == null || impl == null || !impl.EnableFSR3)
                return;
            if (!Active && !Modified)
                return;   // never touch a ratio we did not change (stock game, VR)
            float game = RatioFor(GameMode());
            if (!(game > 0f && game < 1f))
                return;
            float wanted = Active ? DesiredRatio(game) : game;
            float current = ssaa.GetCurrentSSRatio();
            if (Math.Abs(wanted - current) < 0.0001f)
                return;
            Plugin.Log.LogInfo($"[mode] {why}: render ratio {current:F3} -> {wanted:F3} ({Label()}); the FSR context is rebuilt once");
            if (!Active) Modified = false;
            bool was = SetFsr3Patch.InFsr3Switch;
            SetFsr3Patch.InFsr3Switch = true;   // an FSR 3 switch of our own (see SwitchPatch)
            try { ssaa.Switch(game); }           // the Switch prefix turns the game ratio into the wanted one
            finally { SetFsr3Patch.InFsr3Switch = was; }
        }
    }

    // ---- 1.4 ------------------------------------------------------------------------------------------------------------------
    // Smooth ratio steps and the exact resize hook. Game facts and the rule: RatioLogic.cs "smooth ratio steps".
    //   SSAA.Switch postfix   -> AfterSwitch: a deferred ratio is hidden from the frame being recorded (the impl's stored ratio is
    //                            put back), so RenderImage still runs FSR 4 this frame;
    //   OnPostRender postfix  -> the deferred ratio is applied exactly as the game's OnPostRender would (store the pixel size, the
    //                            ratio, ApplySwitch), and after any ApplySwitch with an upscale ratio the new pixel size is stored,
    //                            so the next frame is not a second "size changed" frame;
    //   ApplySwitch postfix   -> RenderScale.Changed (render width, height) for the FSR / RT prewarm subscribers.
    // Any failure turns the smooth path off for the session (one warning) and leaves the game's own path.
    internal static class RatioSteps
    {
        private static readonly RatioLogic.StepState _state = new RatioLogic.StepState();
        private static SSAAImpl _appliedBy;      // ApplySwitch ran on this impl (inside its OnPostRender)
        private static bool _broken, _applying;
        private static int _logs;

        // game members by name (check/FSR/Program.cs section 2); a nested class, so a missing member fails here, not in the callers
        private static class G
        {
            internal static readonly AccessTools.FieldRef<SSAAImpl, float> Next = AccessTools.FieldRefAccess<SSAAImpl, float>("_nextSSRation");
            internal static readonly AccessTools.FieldRef<SSAAImpl, float> Cur = AccessTools.FieldRefAccess<SSAAImpl, float>("_currentSSRatio");
            internal static readonly AccessTools.FieldRef<SSAAImpl, int> PrevW = AccessTools.FieldRefAccess<SSAAImpl, int>("_prevWidth");
            internal static readonly AccessTools.FieldRef<SSAAImpl, int> PrevH = AccessTools.FieldRefAccess<SSAAImpl, int>("_prevHeight");
            internal static readonly AccessTools.FieldRef<SSAAImpl, Camera> Cam = AccessTools.FieldRefAccess<SSAAImpl, Camera>("_currentCamera");
            internal static readonly Action<SSAAImpl> ApplySwitch =
                AccessTools.MethodDelegate<Action<SSAAImpl>>(AccessTools.Method(typeof(SSAAImpl), "ApplySwitch", Type.EmptyTypes));
            internal static void Touch() { }
        }

        /// Resolves the game members once (Plugin.InstallPatches); false = the smooth path stays off (the resize hook still works).
        internal static bool Resolve(out string error)
        {
            try { G.Touch(); error = null; return true; }
            catch (Exception e) { _broken = true; error = (e.InnerException ?? e).Message; return false; }
        }

        internal static void Broken(string where, Exception e)
        {
            if (_broken) return;
            _broken = true;
            _state.Clear();
            Plugin.Log.LogWarning("[mode] smooth ratio steps off for this session (" + where + ": " + e.GetType().Name + ": " + e.Message +
                                  "); ratio changes take the game's own path");
        }

        /// FSR 4 took one of the last maxAgeFrames frames (and may run, and Compare is not showing the game's FSR 3).
        internal static bool Fsr4Rendering(int maxAgeFrames) =>
            Availability.Fsr4MayRun && !Status.Comparing && FsrFrame.LastUpscaleFrame >= 0 && Time.frameCount - FsrFrame.LastUpscaleFrame <= maxAgeFrames;

        internal static void AfterSwitch(SSAAImpl impl)
        {
            if (_broken || _applying || impl == null) return;
            float cur = G.Cur(impl), next = G.Next(impl);
            bool option = FsrSettings.SmoothRatioStepsOn;
            if (!_state.AfterSwitch(impl, cur, next, option, option && Fsr4Rendering(2))) return;
            G.Next(impl) = cur;   // the frame being recorded sees no pending switch: FSR 4 renders it (at the old size)
            if (FsrSettings.DebugLog.Value && _logs++ < 20)
                Plugin.Log.LogInfo("[mode] smooth ratio step: " + cur.ToString("F3") + " -> " + next.ToString("F3") + " applied at the end of frame " + Time.frameCount);
        }

        internal static void ApplySwitchPostfix(SSAAImpl __instance)
        {
            _appliedBy = __instance;
            try
            {
                if (__instance == null) return;
                RenderScale.Raise(__instance.GetInputWidth(), __instance.GetInputHeight());   // same size again = no event
                ScaleTest.OnApplied(__instance);
            }
            catch (Exception e) { if (_logs++ < 20) Plugin.Log.LogWarning("[fsr] render size hook: " + e.GetType().Name + ": " + e.Message); }
        }

        internal static void OnPostRenderPostfix(SSAAImpl __instance)
        {
            bool applied = ReferenceEquals(_appliedBy, __instance);
            _appliedBy = null;
            if (_broken || __instance == null) return;
            try
            {
                float r = _state.TakeAtPostRender(__instance);
                Camera cam = G.Cam(__instance);
                if (r > 0f && cam != null && G.Next(__instance) == G.Cur(__instance))
                {
                    // the game's OnPostRender switch branch, for the ratio deferred this frame; r < 1 (no own RT)
                    _applying = true;
                    try
                    {
                        G.Next(__instance) = r;
                        G.PrevW(__instance) = cam.pixelWidth;
                        G.PrevH(__instance) = cam.pixelHeight;
                        G.Cur(__instance) = r;
                        G.ApplySwitch(__instance);
                    }
                    finally { _applying = false; _appliedBy = null; }
                    applied = true;
                }
                float now = G.Cur(__instance);
                if (applied && FsrSettings.SmoothRatioStepsOn && now > 0f && now < 1f)
                {
                    // the pixel size after ApplySwitch (upscale: camera.rect only, no own RT), so the next frame is not "size changed"
                    G.PrevW(__instance) = cam.pixelWidth;
                    G.PrevH(__instance) = cam.pixelHeight;
                }
            }
            catch (Exception e) { Broken("OnPostRender", e); }
        }
    }

    // Step test key ("FSR: Test > Test: step render ratio", unbound): one press = three steps 1.6x -> 1.7x -> the wanted ratio, about
    // 1 s apart; each step writes one "[fsr] step n" line (RatioLogic.StepLine): frames without FSR 4 between the request and the
    // first frame at the new size, the frame times of the 5 frames after the step, their max over the median of the 30 frames
    // before. With "Smooth ratio steps" off the same key shows the game's path (expected: 2 frames without FSR 4 per step).
    internal static class ScaleTest
    {
        internal static float Override = -1f;    // Modes.WantedNow during the test (the safety net must not undo a step)
        private const int AfterFrames = 5, TimeoutFrames = 120;
        private static float[] _seq;
        private static int _idx, _stepNo;
        private static float _nextAt;
        private static SSAA _ssaa;
        private static bool _measuring;
        private static int _requestFrame, _lastApplied, _noFsr, _afterN;
        private static float _from, _to, _medianBefore;
        private static int _fw, _fh, _tw, _th;
        private static readonly float[] _before = new float[30];
        private static int _beforeN, _beforePos;
        private static readonly float[] _after = new float[AfterFrames];

        internal static bool Running => _seq != null;

        internal static void Press()
        {
            if (_seq != null) { Plugin.Log.LogInfo("[fsr] step test: still running, press ignored"); return; }
            SSAA ssaa = SwitchPatch.SsaaOfLastSwitch;
            if (SwitchPatch.ImplOf(ssaa) == null || !RatioSteps.Fsr4Rendering(2))
            {
                Plugin.Log.LogInfo("[fsr] step test: FSR 4 is not rendering (pick an AMD FSR 4 mode; raid or hideout), nothing changed");
                return;
            }
            _ssaa = ssaa;
            _seq = RatioLogic.StepSequence(Modes.DesiredRatio(Modes.RatioFor(Modes.GameMode())));
            _idx = 0;
            _nextAt = 0f;
            Plugin.Log.LogInfo("[fsr] step test: " + _seq.Length + " steps (1.6x, 1.7x, back to " + Modes.Label() + "), smooth ratio steps " +
                               (FsrSettings.SmoothRatioStepsOn ? "on" : "off"));
        }

        /// Plugin.Update, every frame (allocation-free unless a test runs).
        internal static void Tick()
        {
            float frameMs = Time.unscaledDeltaTime * 1000f;   // the frame before this Update
            int prev = Time.frameCount - 1;
            if (!_measuring)
            {
                _before[_beforePos] = frameMs;
                _beforePos = (_beforePos + 1) % _before.Length;
                if (_beforeN < _before.Length) _beforeN++;
                if (_seq != null && Time.realtimeSinceStartup >= _nextAt) Step();
                return;
            }
            // frames from the request to the first frame after the (last) apply: did FSR 4 render them?
            if (prev >= _requestFrame && (_lastApplied < 0 || prev <= _lastApplied + 1) && FsrFrame.LastUpscaleFrame != prev) _noFsr++;
            if (_lastApplied >= 0 && prev > _lastApplied && _afterN < AfterFrames) _after[_afterN++] = frameMs;
            if (_afterN >= AfterFrames) { Finish(true); return; }
            if (_lastApplied < 0 && Time.frameCount - _requestFrame > TimeoutFrames) Finish(false);
        }

        private static void Step()
        {
            SSAAImpl impl = SwitchPatch.ImplOf(_ssaa);
            if (impl == null) { End("the camera is gone"); return; }
            float r = _seq[_idx];
            bool last = _idx == _seq.Length - 1;
            _from = _ssaa.GetCurrentSSRatio();
            _to = r;
            _stepNo++;
            if (Math.Abs(r - _from) < 1e-4f) { Next(); return; }   // already there (e.g. Balanced is 1.7x)
            Override = last ? -1f : r;
            _fw = impl.GetInputWidth(); _fh = impl.GetInputHeight();
            _tw = _th = 0;
            _requestFrame = Time.frameCount;
            _lastApplied = -1; _noFsr = 0; _afterN = 0;
            _medianBefore = RatioLogic.Median(_before, _beforeN);
            _measuring = true;
            _ssaa.Switch(r);   // outside SetFSR3: the Switch prefix leaves the ratio alone; the postfix may defer it (smooth steps)
        }

        internal static void OnApplied(SSAAImpl impl)
        {
            if (!_measuring || !ReferenceEquals(impl, SwitchPatch.ImplOf(_ssaa))) return;
            _lastApplied = Time.frameCount;
            _tw = impl.GetInputWidth(); _th = impl.GetInputHeight();
        }

        private static void Finish(bool applied)
        {
            _measuring = false;
            if (applied)
                Plugin.Log.LogInfo(RatioLogic.StepLine(_stepNo, _from, _to, _fw, _fh, _tw, _th, FsrSettings.SmoothRatioStepsOn, _noFsr, _after, _afterN, _medianBefore));
            else
                Plugin.Log.LogWarning("[fsr] step " + _stepNo + ": render ratio " + _from.ToString("F3") + " -> " + _to.ToString("F3") +
                                      " was not applied within " + TimeoutFrames + " frames");
            Next();
        }

        private static void Next()
        {
            _idx++;
            _nextAt = Time.realtimeSinceStartup + 1f;
            if (_idx >= _seq.Length) End(null);
        }

        private static void End(string why)
        {
            Plugin.Log.LogInfo("[fsr] step test " + (why == null ? "done" : "stopped: " + why));
            _seq = null; _ssaa = null; _measuring = false; Override = -1f;
        }
    }

    // Full jitter spread and the FSR 4 texture mip bias on the main camera's PostProcessLayer (the one with an
    // SSAA; the scope camera has none). Facts: RatioLogic.cs. Both restore the game's values when they stop acting (setting off,
    // FSR 4 not rendering, Compare), and only when the value is still ours.
    internal static class FsrLookPatches
    {
        private static readonly int DlssParamsId = Shader.PropertyToID("_DLSSParams");
        private static bool _broken;
        private static PostProcessLayer _spreadLayer;   // the layer whose jitterSpread we set (ReferenceEquals null = none)
        private static float _savedSpread = RatioLogic.GameJitterSpread;
        private static bool _biasOn;
        private static Vector4 _savedParams, _written;
        private static int _logs;

        private static class G
        {
            internal static readonly AccessTools.FieldRef<PostProcessLayer, PostProcessRenderContext> Ctx =
                AccessTools.FieldRefAccess<PostProcessLayer, PostProcessRenderContext>("m_CurrentContext");
            internal static readonly AccessTools.FieldRef<PostProcessLayer, Camera> Cam = AccessTools.FieldRefAccess<PostProcessLayer, Camera>("m_Camera");
            internal static void Touch() { }
        }

        internal static bool Resolve(out string error)
        {
            try { G.Touch(); error = null; return true; }
            catch (Exception e) { _broken = true; error = (e.InnerException ?? e).Message; return false; }
        }

        private static Camera MainCamera(PostProcessLayer layer)
        {
            PostProcessRenderContext ctx = G.Ctx(layer);
            if (ctx == null || ctx.SSAA == null) return null;
            return G.Cam(layer);
        }

        private static void Broken(Exception e)
        {
            if (_broken) return;
            _broken = true;
            Plugin.Log.LogWarning("[fsr] jitter spread / texture mip bias off for this session: " + e.GetType().Name + ": " + e.Message);
        }

        /// Before BuildCommandBuffers: this frame's jitter (TemporalAntialiasing.GetJitteredProjectionMatrix) uses the spread.
        internal static void Prefix(PostProcessLayer __instance)
        {
            if (_broken || (!FsrSettings.FullJitterSpreadOn && ReferenceEquals(_spreadLayer, null))) return;
            try
            {
                if (MainCamera(__instance) == null) return;
                TemporalAntialiasing taa = __instance.temporalAntialiasing;
                if (taa == null) return;
                if (RatioLogic.FullSpreadWanted(FsrSettings.FullJitterSpreadOn, RatioSteps.Fsr4Rendering(2), Status.Comparing))
                {
                    if (!ReferenceEquals(_spreadLayer, __instance))
                    {
                        RestoreSpread();
                        _spreadLayer = __instance;
                        _savedSpread = taa.jitterSpread;
                        if (_logs++ < 10) Plugin.Log.LogInfo("[fsr] full jitter spread: " + _savedSpread.ToString("0.00") + " -> 1.00 while FSR 4 renders");
                    }
                    taa.jitterSpread = RatioLogic.FullJitterSpread;
                }
                else if (ReferenceEquals(_spreadLayer, __instance)) RestoreSpread();
            }
            catch (Exception e) { Broken(e); }
        }

        private static void RestoreSpread()
        {
            PostProcessLayer l = _spreadLayer;
            _spreadLayer = null;
            if (l == null || l.temporalAntialiasing == null) return;   // destroyed with its camera
            if (l.temporalAntialiasing.jitterSpread == RatioLogic.FullJitterSpread) l.temporalAntialiasing.jitterSpread = _savedSpread;
            if (_logs++ < 10) Plugin.Log.LogInfo("[fsr] full jitter spread off: back to " + _savedSpread.ToString("0.00"));
        }

        /// After the game picked TAA / DLSS for this frame (and FSR 4 took it inside BuildCommandBuffers): DLSS + our _DLSSParams.
        internal static void Postfix(PostProcessLayer __instance)
        {
            if (_broken || (!FsrSettings.FsrMipBiasOn && !_biasOn)) return;
            try
            {
                Camera cam = MainCamera(__instance);
                if (cam == null) return;
                bool fsrNow = Availability.Fsr4MayRun && !Status.Comparing && FsrFrame.LastUpscaleFrame == Time.frameCount;
                if (RatioLogic.MipBiasWanted(FsrSettings.FsrMipBiasOn, fsrNow, Shader.IsKeywordEnabled("TAA"), Shader.IsKeywordEnabled("DLSS"), true))
                {
                    if (!_biasOn) _savedParams = Shader.GetGlobalVector(DlssParamsId);
                    var v = new Vector4(RatioLogic.MipBias(cam.pixelWidth, Screen.width), 1f, 2f, 3f);   // the game's DLSS layout
                    Shader.DisableKeyword("TAA");
                    Shader.EnableKeyword("DLSS");   // PostProcessLayer.OnPostRender turns both off again after the camera
                    Shader.SetGlobalVector(DlssParamsId, v);
                    if (!_biasOn || Math.Abs(v.x - _written.x) > 0.01f)
                    {
                        if (_logs++ < 10) Plugin.Log.LogInfo("[mip] FSR 4 texture mip bias " + v.x.ToString("0.000") + " (render " + cam.pixelWidth + " of " +
                                                             Screen.width + " px; the game's FSR value is -1)");
                    }
                    _written = v;
                    _biasOn = true;
                }
                else if (_biasOn)
                {
                    _biasOn = false;
                    if (Shader.GetGlobalVector(DlssParamsId) == _written) Shader.SetGlobalVector(DlssParamsId, _savedParams);   // not if DLSS set its own
                    if (_logs++ < 10) Plugin.Log.LogInfo("[mip] FSR 4 texture mip bias off: the game's TAA bias (-1) again");
                }
            }
            catch (Exception e) { Broken(e); }
        }
    }
}
