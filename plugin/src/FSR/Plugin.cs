// FSR module of SPT-Redstone: AMD FSR 4 for SPT 4.1 (Escape from Tarkov client, Unity 2022.3, DX11), with an "AMD FSR 4"
// entry in the game's Graphics settings.
//
// SPT-Redstone FSR module. The native side is SPT-Redstone's own FSR 4 code in ToastRT.dll (rt/, with AMD's FidelityFX loader and
// upscaler and the Agility runtime in rt/D3D12/). See THIRD-PARTY-NOTICES.md.
//
// Harmony targets (resolved by name at start; a missing target is logged and that feature is skipped):
//   SSAAImpl.TryRenderFSR3(RenderTexture, RenderTexture, CommandBuffer)   prefix   (render with FSR 4)
//   SSAAImpl.SetAfterTransparentRT(RenderTexture)                         postfix  (reactive-mask source)
//   SSAA.Switch(float)                                                    prefix   (Native AA and per-scene modes)
//   SSAAImpl.set_EnableFSR3(bool)                                         prefix   (repair of a null call)
//   EFT.CameraControl.CameraManager.SetFSR3(EFSR3Mode)                    prefix + finalizer (the game's mode;
//                                                                          marks the only Switch calls the modes may change)
//   SSAAImpl.UsesFSR3Upscaler()                                           postfix  (texture mip bias, option)
//   1.4: SSAA.Switch postfix, SSAAImpl.ApplySwitch() / OnPostRender() postfixes (smooth ratio steps, RenderScale.Changed),
//        PostProcessLayer.OnPreCull() prefix + postfix (jitter spread, FSR 4 texture mip bias),
//        TemporalAntialiasing.Render(PostProcessRenderContext) prefix (FSR 4 in scopes)
//   EFT.UI.Settings.SettingsScreen.Show(SettingsScreenController)          prefix   (new settings session)
//   EFT.UI.Settings.GraphicsSettingsTab.SetUpFsr3Blocker(SettingDropDown) postfix  (menu)
//   EFT.UI.Settings.GraphicsSettingsTab.Show(GraphicsSettingsGroup, bool) postfix  (menu)
//   EFT.UI.Settings.SettingsScreen+SettingsScreenController.ApplyOldSettings() prefix (menu discard)
//   FgMenu.cs adds a second postfix on GraphicsSettingsTab.Show (Priority.Last) and prefixes on SettingsScreen.Show and
//   ApplyOldSettings (Frame generation / Anti-Lag 2 rows)
using System;
using System.IO;
using System.Reflection;
using BepInEx;
using BepInEx.Logging;
using EFT.CameraControl;
using EFT.Settings.Graphics;
using EFT.UI.Settings;
using HarmonyLib;
using ToastRT;
using UnityEngine;
using UnityEngine.Rendering;

namespace Redstone.Fsr
{
    // The FSR module, a component on the host's GameObject. Guid is the Harmony id, Name the log source; settings are in
    // spt.redstone.cfg under "FSR: ..."; the native files are in BepInEx/plugins/SPT-Redstone/rt (src/Host/Plugin.cs DataDirs).
    // Another mod that also replaces the game's FSR 3 pass is found by its Harmony patches (src/Host/Conflicts.cs): FSR 4 then
    // steps aside for the session.
    // On a graphics card SPT-Redstone does not support, the FSR part stays idle (Redstone.Prereq.FsrIdle).
    public class Plugin : Redstone.ModuleBehaviour
    {
        protected override string LogSourceName => Name;
        private static bool _idle;   // FSR part idle on this GPU (nothing patched, nothing drawn)
        internal static bool Idle => _idle;        // read by the host overlay (src/Host/Overlay.cs)
        internal static string Fatal => _fatal;    // non-null = the FSR start-up failed (the game's FSR 3 is used)
        public const string Guid = "spt.redstone.fsr";
        public const string Name = "SPT-Redstone FSR";
        public const string Version = Redstone.Plugin.Version;

        internal static ManualLogSource Log;
        private static int _patched, _failed;

        internal static int PatchedCount => _patched;
        internal static int FailedCount => _failed;

        // Start-up in stages. The banner is written first; every stage runs in try/catch and a failure is logged as
        // "[FSR] start-up failed at <stage>: <full exception>" (for example, BepInEx rejects an apostrophe in a key name
        // during config binding). If anything before the patches fails, no patch is installed and the game runs exactly as
        // without the mod; a short on-screen note says so (independent of the config).
        private static string _fatal;

        private void Awake()
        {
            AwakeFsr();
        }

        private void AwakeFsr()
        {
            Log = Logger;
            useGUILayout = false;   // OnGUI draws with GUI.* only; skip the per-frame GUILayout pass
            Log.LogInfo("SPT-Redstone FSR module " + Version + ": starting");

            if (!Stage("config (BepInEx/config/" + Redstone.Plugin.Guid + ".cfg, FSR sections)", () => FsrSettings.Bind(Config)))
                return;
            // a card SPT-Redstone does not support: idle (no patch; the game's FSR 3 / DLSS untouched; the host shows the notice)
            string idle = null;
            try
            {
                // the supported-hardware gate (Radeon RX 9000 series, RDNA 4; src/Host/Gpu.cs), after FsrSettings.Bind (its override setting is bound there)
                idle = Redstone.Prereq.FsrIdle(Redstone.Plugin.GpuCheck(), FsrSettings.MenuTestRelabel.Value);
            }
            catch (Exception e) { idle = "graphics card check failed (" + e.Message + ")"; }
            if (idle != null)
            {
                _idle = true;
                Log.LogInfo("[check] idle: " + idle);
                Redstone.Plugin.SetStatus(Redstone.Modules.Fsr, "idle: " + idle);
                return;
            }
            if (!Stage("FSR 4 files and start checks", () => Availability.Init(Redstone.Plugin.PluginDir, Redstone.Plugin.RtDir, Redstone.Plugin.FsrDir)))
                return;
            if (!Stage("patches", InstallPatches))
                return;
            Stage("setting handlers", HookSettings);   // patches are in; without handlers only live F12 changes lag
            // frame generation settings + module (idle unless RedstoneFG.dll was loaded at game start)
            if (Stage("frame generation", () => Redstone.FG.FgConfig.Bind(Config)))
                Stage("frame generation module", () => gameObject.AddComponent<Redstone.FG.FgModule>());
            // AMD Anti-Lag 2, with or without frame generation (after FG: it may use the DLL FG already loaded)
            if (Stage("Anti-Lag 2 settings", () => Redstone.FG.Al2Config.Bind(Config)))
                Stage("Anti-Lag 2 module", () => gameObject.AddComponent<Redstone.FG.Al2Module>());
            FgMenu.Install();   // Graphics menu rows "Frame generation" / "Anti-Lag 2" under the ray tracing rows (never throws; not a Stage)
            Log.LogInfo("ready — choose an AMD FSR 4 mode in Settings > Graphics (the row reads 'FSR 3.0' when FSR 4 cannot run here).");
        }

        private bool Stage(string stage, Action action)
        {
            try
            {
                action();
                return true;
            }
            catch (Exception e)
            {
                Log.LogError("[FSR] start-up failed at " + stage + ": " + e);
                if (_fatal == null)
                {
                    _fatal = "FSR 4 did not start (" + stage + "); the game's own FSR 3 is used. See BepInEx/LogOutput.log.";   // plain wording for players
                    Log.LogError("[FSR] " + (stage == "patches" ? "patches installed so far stay in place; " : "nothing was patched; ") +
                                 "the game runs without this mod's features.");
                }
                return false;
            }
        }

        private static void InstallPatches()
        {
            var h = new Harmony(Guid);
            Patch(h, AccessTools.Method(typeof(SSAAImpl), "TryRenderFSR3", new[] { typeof(RenderTexture), typeof(RenderTexture), typeof(CommandBuffer) }),
                  prefix: M(typeof(FsrRenderHook), nameof(FsrRenderHook.Prefix)), what: "render FSR 3 frames with FSR 4", priority: Priority.First);
            Patch(h, AccessTools.Method(typeof(SSAAImpl), "SetAfterTransparentRT", new[] { typeof(RenderTexture) }),
                  postfix: M(typeof(AfterTransparentSource), nameof(AfterTransparentSource.Postfix)), what: "reactive-mask source");
            Patch(h, AccessTools.Method(typeof(SSAA), "Switch", new[] { typeof(float) }),
                  prefix: M(typeof(SwitchPatch), nameof(SwitchPatch.Prefix)), postfix: M(typeof(SwitchPatch), nameof(SwitchPatch.Postfix)),
                  what: "Native AA and per-scene modes; smooth ratio steps");
            Patch(h, AccessTools.PropertySetter(typeof(SSAAImpl), "EnableFSR3"),
                  prefix: M(typeof(EnableFsr3Guard), nameof(EnableFsr3Guard.Prefix)), what: "guard: FSR 3 off without a game FSR3Wrapper");
            Patch(h, AccessTools.Method(typeof(CameraManager), "SetFSR3", new[] { typeof(EFSR3Mode) }),
                  prefix: M(typeof(SetFsr3Patch), nameof(SetFsr3Patch.Prefix)), finalizer: M(typeof(SetFsr3Patch), nameof(SetFsr3Patch.Finalizer)),
                  what: "observe the game's FSR 3 mode");
            Patch(h, AccessTools.Method(typeof(SSAAImpl), "UsesFSR3Upscaler", Type.EmptyTypes),
                  postfix: M(typeof(UsesFsr3Patch), nameof(UsesFsr3Patch.Postfix)), what: "texture mip bias while FSR 4 upscales");
            Patch(h, AccessTools.Method(typeof(SettingsScreen), "Show", new[] { typeof(SettingsScreen.SettingsScreenController) }),
                  prefix: M(typeof(Menu), nameof(Menu.SettingsOpenedPrefix)), what: "menu: new settings session");
            Patch(h, AccessTools.Method(typeof(GraphicsSettingsTab), "SetUpFsr3Blocker", new[] { typeof(SettingDropDown) }),
                  postfix: M(typeof(Menu), nameof(Menu.SetUpFsr3BlockerPostfix)), what: "menu: find the FSR 3 row");
            Patch(h, AccessTools.Method(typeof(GraphicsSettingsTab), "Show", new[] { typeof(GraphicsSettingsGroup), typeof(bool) }),
                  postfix: M(typeof(Menu), nameof(Menu.ShowPostfix)), what: "menu: AMD FSR 4 row");
            Patch(h, AccessTools.Method(typeof(SettingsScreen.SettingsScreenController), "ApplyOldSettings", Type.EmptyTypes),
                  prefix: M(typeof(Menu), nameof(Menu.ApplyOldSettingsPrefix)), what: "menu: roll back on discard");
            InstallPatches14(h);
            Log.LogInfo("patches installed: " + _patched + ", failed: " + _failed);
        }

        // 1.4: resize hook, smooth ratio steps, full jitter spread, FSR 4 texture mip bias,
        // FSR 4 in scopes. Each one is behind its setting; a missing game member leaves that feature out.
        private static void InstallPatches14(Harmony h)
        {
            Patch(h, AccessTools.Method(typeof(SSAAImpl), "ApplySwitch", Type.EmptyTypes),
                  postfix: M(typeof(RatioSteps), nameof(RatioSteps.ApplySwitchPostfix)), what: "render size changed (RenderScale)");
            if (RatioSteps.Resolve(out string err))
                Patch(h, AccessTools.Method(typeof(SSAAImpl), "OnPostRender", Type.EmptyTypes),
                      postfix: M(typeof(RatioSteps), nameof(RatioSteps.OnPostRenderPostfix)), what: "smooth ratio steps");
            else { _failed++; Log.LogWarning("[patch] not installed (smooth ratio steps): " + err); }
            if (FsrLookPatches.Resolve(out err))
                Patch(h, AccessTools.Method(typeof(UnityEngine.Rendering.PostProcessing.PostProcessLayer), "OnPreCull", Type.EmptyTypes),
                      prefix: M(typeof(FsrLookPatches), nameof(FsrLookPatches.Prefix)), postfix: M(typeof(FsrLookPatches), nameof(FsrLookPatches.Postfix)),
                      what: "FSR 4 jitter spread and texture mip bias");
            else { _failed++; Log.LogWarning("[patch] not installed (FSR 4 jitter spread and texture mip bias): " + err); }
            Patch(h, AccessTools.Method(typeof(UnityEngine.Rendering.PostProcessing.TemporalAntialiasing), "Render",
                                        new[] { typeof(UnityEngine.Rendering.PostProcessing.PostProcessRenderContext) }),
                  prefix: M(typeof(ScopeFsr), nameof(ScopeFsr.RenderPrefix)), what: "FSR 4 in scopes");
        }

        private static void HookSettings()
        {
            // Enable switched in F12 during play: switching off frees the FSR 4 context and its video memory at once; switching on
            // needs nothing here, the next FSR frame or prewarm builds a context again.
            FsrSettings.Enabled.SettingChanged += (sender, args) => OnEnableChanged(FsrSettings.Enabled.Value);
            // Native AA and the per-scene modes take effect at once: one Switch with the new ratio (the game itself re-runs
            // Switch only when a quality setting changes).
            FsrSettings.FullResolution.SettingChanged += (_, __) => Modes.Reapply("Native AA " + (FsrSettings.FullResolution.Value ? "on" : "off"));
            FsrSettings.ModeInRaid.SettingChanged += (_, __) => Modes.Reapply("Mode in raid changed");
            FsrSettings.ModeOutOfRaid.SettingChanged += (_, __) => Modes.Reapply("Mode in hideout and menus changed");
            // FSR 4.1 / 3.1 provider and the FSR device: the native side applies them to the next context (released + prewarmed now)
            FsrSettings.Upscaler.SettingChanged += (_, __) => { FsrFrame.ForgetProvider(); FsrFrame.ReleaseContext(); FsrBackend.Reconfigure("Upscaler changed"); Status.Fsr4StateChanged(); };
            FsrSettings.FsrDevice.SettingChanged += (_, __) =>
            {
                Log.LogInfo("[fsr] FSR device set to " + FsrSettings.FsrDevice.Value + ": applies now (the FSR context is re-created on that device, a short hitch)");
                FsrBackend.Reconfigure("FSR device changed");
                Status.Fsr4StateChanged();
            };
            FsrSettings.DebugLog.SettingChanged += (_, __) => { if (FsrBackend.Ready) FsrBackend.Configure(); };   // native verbose lines
            // 1.4: FSR 4 in scopes frees its context at once when switched off (mip bias / jitter spread restore themselves per frame)
            FsrSettings.ScopeFsr4.SettingChanged += (_, __) => ScopeFsr.SettingChanged();
        }

        private static void OnEnableChanged(bool on)
        {
            Status.Comparing = false;
            if (!on) FsrFrame.ReleaseContext();
            Modes.Reapply(on ? "FSR 4 enabled" : "FSR 4 disabled");
            Status.Fsr4StateChanged();
        }

        private static MethodInfo M(Type t, string name) => AccessTools.Method(t, name);

        private static void Patch(Harmony h, MethodBase target, MethodInfo prefix = null, MethodInfo postfix = null, string what = "", int priority = -1,
                                  MethodInfo finalizer = null)
        {
            try
            {
                if (target == null)
                {
                    _failed++;
                    Log.LogWarning("[patch] not installed (" + what + "): target not found in this game version");
                    return;
                }
                var pre = prefix != null ? new HarmonyMethod(prefix) : null;
                if (pre != null && priority >= 0) pre.priority = priority;   // first among the prefixes (FsrRenderHook steps aside when an earlier one took the frame)
                h.Patch(target, prefix: pre, postfix: postfix != null ? new HarmonyMethod(postfix) : null,
                        finalizer: finalizer != null ? new HarmonyMethod(finalizer) : null);
                _patched++;
                Log.LogInfo("[patch] " + target.DeclaringType?.FullName + "." + target.Name + " (" + what + ")");
            }
            catch (Exception e)
            {
                _failed++;
                Log.LogError("[patch] failed (" + what + "): " + e);
            }
        }

        // Frames to wait at most for Redstone.Conflicts (it runs on the first frame through BepInEx's ThreadingHelper): the native side
        // of FSR 4 does not start before another mod's FSR 3 replacement could be seen.
        private const int ConflictWaitFrames = 300;

        // Per frame: FsrFrame.IdleCheck (capture buffers off while FSR 4 is not rendering), the native start and stats, prewarm,
        // pending mode re-applies, the status line, keys and scene tracking.
        private void Update()
        {
            if (_idle) { Status.IdleUpdate(); return; }   // idle: only the idle status, nothing of FSR (the overlay is the host's)
            if (_fatal != null)
            {
                FatalTick();
                return;
            }
            if (Availability.Conflict)
            {
                Status.Update();
                return;
            }
            FsrFrame.IdleCheck();
            if (!Redstone.Conflicts.Ran && Time.frameCount < ConflictWaitFrames) { Status.Update(); return; }   // the first-frame conflict check first
            if (Availability.Fsr4MayRun) FsrSettings.FirstStartPick();   // 1.5.3: a new install picks AMD FSR 4 Quality once
            if (Availability.Fsr4MayRun) FsrBackend.Tick();   // native start (once), stats, the native log in FSR-only sessions
            else RtHost.DrainIfIdle();
            Prewarm.Poll();
            ScopeFsr.Tick();
            if (ToastRT.RtHotkey.Pressed(FsrSettings.TestStepRatioKey)) ScaleTest.Press();   // step test key (unbound by default)
            ScaleTest.Tick();
            if (Availability.ReapplyPending)
            {
                Availability.ReapplyPending = false;   // not from inside FsrFrame.Upscale
                Modes.Reapply("FSR 4 stopped");
            }
            if (Modes.PendingFixFor != null)
            {
                SSAA target = Modes.PendingFixFor;     // mismatch seen on this camera (Modes.CheckRendered)
                Modes.PendingFixFor = null;
                Modes.Reapply("rendered ratio did not match the setting", target);
            }
            Status.Update();
        }

        // ------------------------------------------------------------------ prewarm points (FSR 4 context created off the first frame)
        // The context for the next scene's size is created where a hitch is hidden: the main menu after start (the hideout / menu
        // mode), the scene change into a loading screen (Menu -> Hideout / Raid, Raid -> Menu), and a Settings Save or F12 change of
        // the FSR mode, Native AA or the resolution. Polled 4 times per second: the wanted (scene kind, ratio, output size, flags)
        // is compared with the last one asked for; at most one prewarm per change, none when the live context already has the size.
        internal static class Prewarm
        {
            private static string _lastKey;
            private static SceneKind _lastKind = SceneKind.Menu;
            private static string _force;
            private static float _next;
            // render sizes seen in FsrFrame.Upscale per output size and ratio (Unity's rounding of the camera rect, learned)
            private static readonly int[] _ow = new int[8], _oh = new int[8], _rw = new int[8], _rh = new int[8];
            private static int _n, _pos;

            /// Next poll prewarms even when the wanted size did not change (context released, provider / device changed).
            internal static void Force(string why) { _force = why; _lastKey = null; }

            internal static void Observe(int rw, int rh, int ow, int oh)
            {
                for (int i = 0; i < _n; i++)
                    if (_ow[i] == ow && _oh[i] == oh && _rw[i] == rw && _rh[i] == rh) return;
                _ow[_pos] = ow; _oh[_pos] = oh; _rw[_pos] = rw; _rh[_pos] = rh;
                _pos = (_pos + 1) % _ow.Length;
                if (_n < _ow.Length) _n++;
            }

            private static int Learned(int outPx, int[] outs, int[] ins, float ratio)
            {
                int guess = FsrRules.RenderSize(outPx, ratio);
                for (int i = 0; i < _n; i++)
                    if (outs[i] == outPx && Math.Abs(ins[i] - guess) <= 1) return ins[i];
                return guess;
            }

            internal static void Poll()
            {
                float now = Time.realtimeSinceStartup;
                if (now < _next) return;
                _next = now + 0.25f;
                if (!FsrBackend.Ready || !Availability.Fsr4MayRun || Status.Comparing) return;
                EFSR3Mode gm = Modes.GameMode();
                if (gm == EFSR3Mode.Off) return;   // FSR 3/4 not chosen in the Graphics menu: nothing to prepare
                SceneKind kind = Modes.CurrentKind();
                EModeChoice choice = kind == SceneKind.Raid ? FsrSettings.ModeInRaid.Value : FsrSettings.ModeOutOfRaid.Value;
                float ratio = RatioLogic.Desired(choice, FsrSettings.FullResolution.Value, RatioLogic.GameRatio((int)gm));
                if (!(ratio > 0f && ratio < 1f)) return;
                int ow = Screen.width, oh = Screen.height;
                if (ow <= 0 || oh <= 0) return;
                uint flags = FsrFrame.LastContextFlags != 0 ? FsrFrame.LastContextFlags
                    : FsrRules.ContextFlags(true, FsrSettings.InfiniteDepth.Value, FsrSettings.UpscalerChoice == UpscalerVersion.Fsr4WithFallback,
                                            FsrRules.ReactiveWanted(FsrSettings.AutoReactive.Value, FsrFrame.ProviderFsr4Hint));
                string key = kind + "|" + ratio.ToString("F4") + "|" + ow + "x" + oh + "|" + flags;
                if (key == _lastKey) return;
                string why = _force ?? (_lastKey == null ? (kind == SceneKind.Menu ? "main menu" : "start") :
                                        kind != _lastKind ? "scene " + _lastKind + " -> " + kind : "settings changed");
                _lastKey = key; _lastKind = kind; _force = null;
                int rw = Learned(ow, _ow, _rw, ratio), rh = Learned(oh, _oh, _rh, ratio);
                if (FsrBackend.CtxRenderW == rw && FsrBackend.CtxRenderH == rh && FsrBackend.CtxOutW == ow && FsrBackend.CtxOutH == oh)
                    return;   // the live context already has this size
                if (FsrBackend.Prewarm(rw, rh, ow, oh, flags))
                    Log.LogInfo("[fsr] prewarm " + rw + "x" + rh + " -> " + ow + "x" + oh + " (" + why + ", " + Modes.Name(choice) + ")");
            }
        }

        // ---- start-up failure note (uses nothing from the config): 20 s once the main menu is likely up, and 15 s
        //      whenever a raid or the hideout starts.
        private static float _fatalUntil, _fatalNextPoll;
        private static bool _fatalShownOnce;
        private static object _fatalWorld;
        private static GUIStyle _fatalStyle;

        private static void FatalTick()
        {
            float now = Time.realtimeSinceStartup;
            if (!_fatalShownOnce && now > 60f) { _fatalShownOnce = true; _fatalUntil = now + 20f; }
            if (now < _fatalNextPoll) return;
            _fatalNextPoll = now + 1f;
            try
            {
                object gw = Comfort.Common.Singleton<EFT.GameWorld>.Instantiated ? Comfort.Common.Singleton<EFT.GameWorld>.Instance : null;
                if (gw != null && !ReferenceEquals(gw, _fatalWorld)) _fatalUntil = now + 15f;
                _fatalWorld = gw;
            }
            catch { }
        }

        private void OnGUI()
        {
            if (_idle) { Status.IdleOnGUI(); return; }   // idle: only the idle status line (the overlay is the host's Overlay.cs)
            if (_fatal != null)
            {
                if (Event.current.type != EventType.Repaint || Time.realtimeSinceStartup >= _fatalUntil) return;
                if (_fatalStyle == null)
                    _fatalStyle = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleCenter, fontStyle = FontStyle.Bold, wordWrap = true };
                _fatalStyle.fontSize = Mathf.Clamp(Screen.height / 55, 13, 36);
                _fatalStyle.normal.textColor = new Color(1f, 0.75f, 0.3f, 1f);
                GUI.Label(new Rect(0, Screen.height * 0.07f, Screen.width, _fatalStyle.fontSize * 3f), _fatal, _fatalStyle);
                return;
            }
            Status.OnGUI();
        }
    }
}
