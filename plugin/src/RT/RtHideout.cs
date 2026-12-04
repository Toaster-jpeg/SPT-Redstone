// RtHideout.cs - ray tracing in the hideout: GI + AO + lamps + the flashlight shadows, frame-relative game-match cap,
// no reflections.
//
// The game's hideout is one scene (bunker_2) with a HideoutGameWorld (LocationId "hideout"). Upgrades, lighting levels and the
// garbage piles do not load anything: every area level is already in the scene and is only switched on and off (SetActive). So:
//   - Scene read (RtScene): a HideoutGameWorld is read while "Ray tracing in the hideout" is on and the native DLL announces
//     "match-frame". Objects under an inactive "switchable root" (HideoutAreaLevel, HideoutAreaDefaultLevel, LightLevel, the
//     garbage Floor / Wall objects, the children a level switches on itself) count as present (RtSceneFilter.CountsAsLoaded,
//     RtLamps.CanEverShine), so every level is in the scene once.
//   - Registry: every kept instance below a switchable root gets the chain of its switchable ancestors. An instance whose chain is
//     not fully active is written with mask 0. Each frame with a ready scene, after a game hook (level enable / disable, area
//     visibility, lighting level, garbage) and every PollFrames frames anyway, the chains are evaluated (a few hundred activeSelf
//     reads) and the instances of changed chains get their mask flipped through RtSceneUpdateInstances (RT_UPD_MASK; native applies
//     it on the next drawn frame with RT_FF_DYNAMIC, so no rebuild). Door parts (mask RT_MASK_DOOR) stay with RtDynamic.
//   - Spawned content (customization items: walls, floors, posters, ...) is new geometry: 2 s after the last change the scene is
//     read again (RtScene.RebuildHideout); "Rebuild hideout scene" in F12 does the same by hand. The game's own lighting shows for
//     the 1-2 s of the read and build.
//   - Menus: the hideout scene and its GameWorld stay loaded while the player is in the menus. The scene is kept (memory only) and
//     nothing is drawn while the hideout is hidden: HideoutController.HideHideout postfix (hidden) / HideoutSelectedHandler prefix
//     (shown) and the FPS camera's active state. It is released with the world (a raid's map load unloads the hideout first).
//   - Look and lighting: RtCalibMaps rows "hideout" / "suburbs" (no sky, no sun, the game's ambient kept, frame-relative bound,
//     no reflections).
//   - Failure: any exception in hideout code turns ray tracing in the hideout off for the session (scene released, the game's
//     own lighting) and leaves raids alone; one log line and one notice.
//   - Probe (logged on every visit): AmbientLight / sky / sun objects found, RenderSettings ambient,
//     MainPlayer, LocationId, the FPS camera's state, and every show / menu / raid transition, so the first visit
//     shows how the hideout is lit.
// 1.4: the power edge and the lighting level. HideoutController.EnergySupplyChanged(bool) (generator on / out of
//   fuel) and HideoutArea.SetLightingLevel(ELightingLevel) are hooked: the chains are evaluated at once and then every frame for
//   PowerSeconds, because the game's ambiance objects switch staggered, seconds after the edge (AmbianceObject: Pattern.Delay +
//   AreaTemplate.PowerDelays). Lamps switched that way also pass LampController.Switch (RtLamps' own postfix). The hideout camera
//   flashlight (HideoutCameraFlashlight on the FPS camera: on while an area is selected in an unlit room) is registered with the
//   dynamic-light registry as a pinned TacticalDevice on its SetState (the registry reads its DOTween fade every frame); it follows
//   "Flashlights in bounce".
// Cost on the main thread: the chain evaluation (a few hundred activeSelf reads every PollFrames frames and after a hook); the
// probe's per-frame transition check (two bool reads). Allocations only when something changes.
using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Configuration;
using Comfort.Common;
using EFT;
using HarmonyLib;
using UnityEngine;

namespace ToastRT
{
    internal static class RtHideout
    {
        internal const string KeyEnable = "Ray tracing in the hideout", KeyRebuild = "Rebuild hideout scene";
        internal const float RebuildDelay = 2f;     // seconds after the last customization change
        internal const int PollFrames = 15;         // safety poll of every chain

        internal static ConfigEntry<bool> Enable, RebuildNow;

        internal static void Bind(ConfigFile c)
        {
            Enable = c.Bind(RtConfig.S1, KeyEnable, true, new ConfigDescription(
                // default on; the hideout scene is read on entry and kept while you are in the menus
                "Ray-traced bounce light, corner shading and lamp light in your hideout. Never brighter than 20 % above the game's " +
                "own lighting there. Off = the game's own lighting in the hideout (raids are not affected). A change applies at once.",
                null, new Redstone.ConfigurationManagerAttributes { Order = 905 }));
            RebuildNow = c.Bind(RtConfig.S1, KeyRebuild, false, new ConfigDescription(
                "Reads the hideout again for ray tracing (after a mod placed new objects there). It switches itself off again. " +
                "The game's own lighting shows for a second or two.",
                null, new Redstone.ConfigurationManagerAttributes { Order = 904, IsAdvanced = true }));
        }

        // ------------------------------------------------------------------ state
        internal static bool InHideout;   // the traced world is a HideoutGameWorld (RtScene)
        internal static bool Hidden;      // HideHideout seen (menus); cleared by HideoutSelectedHandler
        internal static bool Failed;      // an error in hideout code: off for this session
        internal static int Rebuilds;
        private static bool _hooks;

        /// Ray tracing may read and draw the hideout: setting on, no earlier error, and a native DLL with the frame-relative bound.
        internal static bool Allowed => (Enable == null || Enable.Value) && !Failed && RtHost.NativeMatchFrame;

        /// The menu predicate (pure): draw unless this is the hideout and it is hidden behind the menus or its camera is off.
        internal static bool ShownRule(bool inHideout, bool hidden, bool camActive) => !inHideout || (!hidden && camActive);

        /// Drawn now (RtFrame.NotWanted asks this only in the hideout).
        internal static bool Shown
        {
            get
            {
                Camera c = RtFrame.Cam;
                return ShownRule(InHideout, Hidden, c == null || c.isActiveAndEnabled);   // no camera yet: RtFrame reports that itself
            }
        }

        // ------------------------------------------------------------------ flags (RtConfig.FrameFlags / ShaderFlags)
        /// RT_FF_DYNAMIC while hideout mask flips may be pending (RtDynamic sets it too when it has a pool).
        internal static uint FrameFlags() => InHideout && _entries.Count > 0 && RtScene.State == RtNative.SceneReady ? RtNative.FfDynamic : 0u;
        /// RT_CF_MATCH_FRAME on maps whose row asks for the frame-relative bound (hideout, suburbs).
        internal static uint ShaderFlags() => RtCalibMaps.Current.Bound == RtCalibMaps.BoundFrame ? RtNative.CfMatchFrame : 0u;

        // ------------------------------------------------------------------ switchable roots (one set per hideout read)
        private static readonly HashSet<int> _roots = new HashSet<int>();
        internal static int RootCount => _roots.Count;

        /// Is this GameObject (instance id) one the hideout switches on and off by itself? Always false outside the hideout.
        internal static bool IsSwitchableRoot(int goId) => _roots.Count > 0 && _roots.Contains(goId);

        /// Per inactive ancestor: it does not make the object absent when it is active, a culling list deactivated it, or the
        /// hideout switches it (pure; RtSceneFilter.CountsAsLoaded and the offline tests use it).
        internal static bool AncestorOk(bool activeSelf, bool culled, bool switchable) => activeSelf || culled || switchable;

        /// The whole chain (pure, for the tests): present when every ancestor is ok.
        internal static bool PresentRule(bool[] activeSelf, bool[] culled, bool[] switchable)
        {
            for (int i = 0; i < activeSelf.Length; i++) if (!AncestorOk(activeSelf[i], culled[i], switchable[i])) return false;
            return true;
        }

        private static void AddRoot(GameObject g) { if (g != null) _roots.Add(g.GetInstanceID()); }
        private static void AddRoot(Transform t) { if (t != null) _roots.Add(t.gameObject.GetInstanceID()); }

        /// RtScene.Run, before the renderers are tested (hideout only): the switchable roots of the loaded scenes.
        internal static void BeginRead()
        {
            ClearRegistry();
            _roots.Clear();
            int levels = 0, defaults = 0, lights = 0, garbage = 0, children = 0;
            foreach (EFT.Hideout.HideoutAreaLevel l in Resources.FindObjectsOfTypeAll<EFT.Hideout.HideoutAreaLevel>())
            {
                if (l == null || !l.gameObject.scene.IsValid()) continue;
                levels++;
                AddRoot(l.gameObject);
                AddRoot(l._immediateEnable);
                // Enable(): every direct child of HighlightTransform (the level itself when not set) is switched on
                Transform h = l._highlightTransform != null ? l._highlightTransform : l.transform;
                AddRoot(h);
                foreach (Transform ch in h) { AddRoot(ch); children++; }
                var gc = l._garbageController;
                if (gc != null)
                {
                    if (gc._floorGarbage != null) { AddRoot(gc._floorGarbage); garbage++; }
                    if (gc._wallGarbage != null) { AddRoot(gc._wallGarbage); garbage++; }
                }
                // garbage objects are found by name in Init (parent "garbage", children "Floor" / "Wall"); also before Init ran
                Transform g = l.transform.Find("garbage");
                if (g != null) { Transform f = g.Find("Floor"), w = g.Find("Wall"); if (f != null) { AddRoot(f); garbage++; } if (w != null) { AddRoot(w); garbage++; } }
            }
            foreach (EFT.Hideout.HideoutAreaDefaultLevel d in Resources.FindObjectsOfTypeAll<EFT.Hideout.HideoutAreaDefaultLevel>())
                if (d != null && d.gameObject.scene.IsValid()) { defaults++; AddRoot(d.gameObject); }
            foreach (EFT.Hideout.LightLevel ll in Resources.FindObjectsOfTypeAll<EFT.Hideout.LightLevel>())
                if (ll != null && ll.gameObject.scene.IsValid()) { lights++; AddRoot(ll.gameObject); }
            RtModule.Log("[hideout] switchable roots: " + _roots.Count + " (" + levels + " area levels, " + defaults + " default levels, " + lights
                         + " lighting levels, " + garbage + " garbage objects, " + children + " level children switched on with their level)");
        }

        // ------------------------------------------------------------------ registry (instances below switchable roots)
        private struct Entry { internal int Chain, Enum, Global; internal uint Mask; }
        private static readonly List<Entry> _entries = new List<Entry>();
        private static readonly Dictionary<int, int> _entryOfEnum = new Dictionary<int, int>();   // enumeration index -> entry
        private static readonly Dictionary<int, int> _chainOf = new Dictionary<int, int>();       // innermost root id -> chain
        private static readonly List<GameObject[]> _chainObjs = new List<GameObject[]>();
        private static bool[] _chainVis = new bool[0];         // last state sent (or written at the hand-over)
        private static bool[] _visNow = new bool[0];
        private static int[] _chainFirst = new int[0], _chainCount = new int[0], _byChain = new int[0];
        private static int _rowStamp = -1;                     // chain visibility read once per instance pass
        private static bool[] _rowVisKnown = new bool[0];
        private static RtInstanceUpdate[] _upd = new RtInstanceUpdate[256];
        private static int _hiddenAtRead, _flips, _flipLogs;
        private static bool _dirty;
        private static int _nextPoll;

        internal static int Tracked => _entries.Count;
        internal static int Chains => _chainObjs.Count;

        private static void ClearRegistry()
        {
            _entries.Clear(); _entryOfEnum.Clear(); _chainOf.Clear(); _chainObjs.Clear();
            _chainVis = new bool[0]; _visNow = new bool[0]; _chainFirst = new int[0]; _chainCount = new int[0]; _byChain = new int[0]; _rowVisKnown = new bool[0];
            _rowStamp = -1; _hiddenAtRead = 0; _dirty = false;
        }

        /// RtScene.Consider: a kept instance (enumeration index) of renderer r with mask. Hideout only; door parts are RtDynamic's.
        internal static void OnInstanceAdded(Renderer r, int enumIndex, uint mask)
        {
            if (!InHideout || _roots.Count == 0 || r == null || mask == RtNative.MaskDoor || mask == 0u) return;
            Transform inner = null;
            int n = 0;
            for (Transform t = r.transform; t != null; t = t.parent)
                if (_roots.Contains(t.gameObject.GetInstanceID())) { if (inner == null) inner = t; n++; }
            if (inner == null) return;
            int key = inner.gameObject.GetInstanceID();
            if (!_chainOf.TryGetValue(key, out int c))
            {
                var objs = new GameObject[n];
                int k = 0;
                for (Transform t = inner; t != null; t = t.parent)
                    if (_roots.Contains(t.gameObject.GetInstanceID())) objs[k++] = t.gameObject;
                c = AddChain(key, objs);
            }
            RegisterEntry(c, enumIndex, mask);
        }

        private static int AddChain(int key, GameObject[] objs)
        {
            int c = _chainObjs.Count;
            _chainObjs.Add(objs);
            _chainOf[key] = c;
            return c;
        }

        /// The bookkeeping part of OnInstanceAdded (no Unity calls; the offline test drives it with plain chain numbers).
        internal static void RegisterEntry(int chain, int enumIndex, uint mask)
        {
            _entryOfEnum[enumIndex] = _entries.Count;
            _entries.Add(new Entry { Chain = chain, Enum = enumIndex, Global = -1, Mask = mask });
        }

        /// Test hook: n chains without GameObjects (their visibility is given to RowMask / Changes directly).
        internal static void TestChains(int n) { ClearRegistry(); for (int i = 0; i < n; i++) _chainObjs.Add(new GameObject[0]); }

        /// RtScene's instance pass, before row `row` is written for enumeration index enumIndex: remember the row and write mask 0
        /// when the instance's chain is not fully active right now.
        internal static void OnRow(int enumIndex, int row, ref uint mask)
        {
            if (_entries.Count == 0 || !_entryOfEnum.TryGetValue(enumIndex, out int e)) return;
            Entry en = _entries[e];
            en.Global = row;   // made global in OnInstancesAdded
            _entries[e] = en;
            int c = en.Chain;
            EnsureChainArrays();
            if (_rowStamp != _chainObjs.Count) { _rowStamp = _chainObjs.Count; Array.Clear(_rowVisKnown, 0, _rowVisKnown.Length); }
            if (!_rowVisKnown[c]) { _chainVis[c] = Eval(_chainObjs[c]); _rowVisKnown[c] = true; }
            mask = RowMask(mask, _chainVis[c]);
        }

        /// Pure: the mask written at the hand-over.
        internal static uint RowMask(uint mask, bool chainVisible) => chainVisible ? mask : 0u;

        /// Test hook: the visibility a chain had when its rows were written.
        internal static void TestRowVisibility(int chain, bool vis) { EnsureChainArrays(); _chainVis[chain] = vis; _rowVisKnown[chain] = true; _rowStamp = _chainObjs.Count; }

        private static void EnsureChainArrays()
        {
            int n = _chainObjs.Count;
            if (_chainVis.Length == n) return;
            Array.Resize(ref _chainVis, n); Array.Resize(ref _visNow, n); Array.Resize(ref _rowVisKnown, n);
        }

        /// After RtSceneAddInstances (first global instance index): rows become global indices; entries are grouped by chain.
        internal static void OnInstancesAdded(int firstGlobal)
        {
            if (_entries.Count == 0) return;
            EnsureChainArrays();
            int kept = 0;
            for (int i = 0; i < _entries.Count; i++)
            {
                Entry en = _entries[i];
                if (en.Global < 0 || firstGlobal < 0) continue;   // dropped at the pointer pass
                en.Global += firstGlobal;
                _entries[kept++] = en;
            }
            _entries.RemoveRange(kept, _entries.Count - kept);
            _entryOfEnum.Clear();
            int nc = _chainObjs.Count;
            _chainFirst = new int[nc]; _chainCount = new int[nc]; _byChain = new int[_entries.Count];
            for (int i = 0; i < _entries.Count; i++) _chainCount[_entries[i].Chain]++;
            for (int c = 1; c < nc; c++) _chainFirst[c] = _chainFirst[c - 1] + _chainCount[c - 1];
            var fill = new int[nc];
            _hiddenAtRead = 0;
            for (int i = 0; i < _entries.Count; i++)
            {
                int c = _entries[i].Chain;
                _byChain[_chainFirst[c] + fill[c]++] = i;
                if (!_chainVis[c]) _hiddenAtRead++;
            }
            _flips = 0; _flipLogs = 0; _dirty = true;
            RtModule.Log("[hideout] " + _entries.Count + " instances below switchable roots in " + nc + " chains; " + _hiddenAtRead
                         + " written with mask 0 (their level is off now); upgrades, lighting levels and garbage flip masks without a rebuild");
        }

        /// Pure part of the mask flip: the instances of chains whose visibility changed (vis = now). Fills the update list and
        /// returns how many; the sent state follows vis.
        internal static int Changes(bool[] vis)
        {
            int n = 0;
            for (int c = 0; c < vis.Length && c < _chainVis.Length; c++)
            {
                if (vis[c] == _chainVis[c]) continue;
                _chainVis[c] = vis[c];
                int f = c < _chainFirst.Length ? _chainFirst[c] : 0, cnt = c < _chainCount.Length ? _chainCount[c] : 0;
                if (_upd.Length < n + cnt) Array.Resize(ref _upd, Math.Max(n + cnt, _upd.Length * 2));
                for (int k = 0; k < cnt; k++)
                {
                    Entry en = _entries[_byChain[f + k]];
                    _upd[n++] = new RtInstanceUpdate { instance = en.Global, mask = vis[c] ? en.Mask : 0u, flags = RtNative.UpdMask };
                }
            }
            return n;
        }

        /// Test hook: one staged update.
        internal static uint TestUpdate(int i, out int instance) { instance = _upd[i].instance; return _upd[i].mask; }

        private static bool Eval(GameObject[] chain)
        {
            for (int i = 0; i < chain.Length; i++) { GameObject g = chain[i]; if (g == null || !g.activeSelf) return false; }
            return true;
        }

        // ------------------------------------------------------------------ per frame (RtScene.Tick, ready hideout scene)
        private static float _rebuildAt = -1f;
        private static string _rebuildWhy = "";

        internal static void Tick()
        {
            if (!InHideout) return;
            try
            {
                if (RebuildNow != null && RebuildNow.Value) { RebuildNow.Value = false; RequestRebuild("F12 \"" + KeyRebuild + "\"", 0f); }
                if (_rebuildAt > 0f && Time.realtimeSinceStartup >= _rebuildAt)
                {
                    _rebuildAt = -1f;
                    Rebuilds++;
                    RtScene.RebuildHideout(_rebuildWhy);
                    return;
                }
                if (_entries.Count == 0) return;
                int fc = Time.frameCount;
                if (!_dirty && fc < _nextPoll && !(Time.unscaledTime < _powerUntil)) return;
                _nextPoll = fc + PollFrames;
                bool hook = _dirty;
                _dirty = false;
                EnsureChainArrays();
                for (int c = 0; c < _chainObjs.Count; c++) _visNow[c] = Eval(_chainObjs[c]);
                int n = Changes(_visNow);
                if (n == 0) return;
                int rc = RtNative.RtSceneUpdateInstances(_upd, n);
                _flips += n;
                if (_flipLogs < 30 || rc < 0)
                {
                    _flipLogs++;
                    int on = 0; for (int i = 0; i < n; i++) if (_upd[i].mask != 0u) on++;
                    RtModule.Log("[hideout] " + n + " instance masks flipped (" + on + " shown, " + (n - on) + " hidden; " + (hook ? "after a game hook" : "found by the poll")
                                 + ", rc " + rc + "), " + _flips + " this visit");
                }
            }
            catch (Exception e) { Fail("mask update", e); }
        }

        /// A rebuild after delay seconds (0 = next frame); a later request moves it.
        internal static void RequestRebuild(string why, float delay)
        {
            _rebuildWhy = why;
            _rebuildAt = Time.realtimeSinceStartup + Mathf.Max(delay, 0.001f);
        }

        // ------------------------------------------------------------------ world changes (RtScene)
        /// A HideoutGameWorld became the traced world (or a raid world: hideout false).
        internal static void EnterWorld(bool hideout)
        {
            InHideout = hideout;
            Hidden = false;
            _rebuildAt = -1f;
            if (hideout) { Rebuilds = 0; _probeDone = false; RtModule.Log("[hideout] entering the hideout: reading it for ray tracing (\"" + KeyEnable + "\" on)"); }
        }

        /// The scene is dropped for a re-read: forget the registry (the roots are collected again by BeginRead).
        internal static void SceneDropped() => ClearRegistry();

        /// The world is gone (raid load, logout) or ray tracing in the hideout was switched off.
        internal static void EndWorld()
        {
            if (InHideout && (_flips > 0 || Rebuilds > 0)) RtModule.Log("[hideout] visit over: " + _flips + " instance masks flipped, " + Rebuilds + " rebuild(s)");
            InHideout = false; Hidden = false; _rebuildAt = -1f; _flips = 0;
            ClearRegistry(); _roots.Clear();
        }

        internal static void Fail(string where, Exception e)
        {
            if (Failed) return;
            Failed = true;
            RtModule.Log("[hideout] error in " + where + ": ray tracing in the hideout is off until the game restarts (raids are not affected): " + e);
            Redstone.Notices.Once("rt.hideout.fault", RtNotices.HideoutError());
            // RtFrame stops drawing at once (NotWanted: Failed); RtScene releases the scene at its next tick (Allowed is false)
        }

        // ------------------------------------------------------------------ game hooks
        private static void Dirty() { _dirty = true; }

        // ---- 1.4: power edge, lighting level, camera flashlight
        internal const float PowerSeconds = 10f;
        private static float _powerUntil;
        private static int _powerLogs, _flashHandle;
        private static void PowerPostfix(bool value)
        {
            try
            {
                _dirty = true; _powerUntil = Time.unscaledTime + PowerSeconds;
                if (_powerLogs++ < 20) RtModule.Log("[hideout] power " + (value ? "on" : "off") + ": lamps and switchable parts followed every frame for " + PowerSeconds.ToString("0") + " s");
            }
            catch (Exception) { }
        }
        private static void LevelPostfix(EFT.Hideout.ELightingLevel level)
        {
            try
            {
                _dirty = true; _powerUntil = Time.unscaledTime + PowerSeconds;
                if (_powerLogs++ < 20) RtModule.Log("[hideout] lighting level " + level + ": switchable parts followed every frame for " + PowerSeconds.ToString("0") + " s");
            }
            catch (Exception) { }
        }
        private static void FlashlightPostfix(EFT.Hideout.HideoutCameraFlashlight __instance, bool active)
        {
            try
            {
                if (__instance == null) return;
                Light l = __instance._flashlight;
                bool want = l != null && (RtSrcTactical.Enabled == null || RtSrcTactical.Enabled.Value) && RtLamps.LampIndexOfLight(l) < 0;
                if (want && !RtDynamicLights.IsValid(_flashHandle))
                {
                    _flashHandle = RtDynamicLights.Register(l, RtDynKind.TacticalDevice, __instance, 1f, true);
                    RtModule.Log("[hideout] camera flashlight '" + l.name + "' " + (_flashHandle != 0 ? "registered (pinned; follows its fade)" : "not registered (pool full)")
                                 + ", " + l.type + " " + l.range.ToString("0.#") + " m, state " + (active ? "on" : "off"));
                }
                else if (!want && RtDynamicLights.IsValid(_flashHandle)) { RtDynamicLights.Unregister(_flashHandle); _flashHandle = 0; }
            }
            catch (Exception) { }
        }
        private static void CustomizationChanged()
        {
            try
            {
                if (!InHideout) return;
                int phase = RtScene.HideoutPhase();
                if (phase == 0) { RtScene.SettleAgain(); return; }   // not read yet: the read that is coming sees it
                RequestRebuild("hideout customization changed", RebuildDelay);
            }
            catch (Exception) { }
        }
        private static void HidePostfix()
        {
            try { if (!Hidden) { Hidden = true; RtModule.Log("[hideout] HideHideout: the hideout went behind the menus (nothing drawn, scene kept)"); } }
            catch (Exception) { }
        }
        private static void ShowPrefix()
        {
            try { if (Hidden) RtModule.Log("[hideout] HideoutSelectedHandler: the hideout is shown again"); Hidden = false; }
            catch (Exception) { }
        }

        /// RtModule start-up. Every hook is optional (the poll and the camera state cover a missing one); never throws.
        internal static void Install(Harmony h, Action<string> warn)
        {
            if (_hooks) return;
            _hooks = true;
            int ok = 0, want = 0;
            void P(Type t, string name, string post, bool prefix = false)
            {
                want++;
                try
                {
                    MethodInfo m = AccessTools.DeclaredMethod(t, name);
                    if (m == null) throw new MissingMethodException(t.FullName + "." + name);
                    var hm = new HarmonyMethod(AccessTools.Method(typeof(RtHideout), post));
                    if (prefix) h.Patch(m, prefix: hm); else h.Patch(m, postfix: hm);
                    ok++;
                }
                catch (Exception e) { warn?.Invoke("[hideout] hook " + t.Name + "." + name + " not installed (" + e.Message + "): the safety poll / camera state cover it"); }
            }
            P(typeof(EFT.Hideout.HideoutAreaLevel), "Enable", nameof(Dirty));
            P(typeof(EFT.Hideout.HideoutAreaLevel), "Disable", nameof(Dirty));
            P(typeof(EFT.Hideout.HideoutAreaLevel), "SetLightLevel", nameof(Dirty));
            P(typeof(EFT.Hideout.HideoutAreaLevel), "SetAvailableLightingLevels", nameof(Dirty));
            P(typeof(EFT.Hideout.HideoutAreaLevel), "UpdateGarbage", nameof(Dirty));
            P(typeof(EFT.Hideout.HideoutAreaDefaultLevel), "Enable", nameof(Dirty));
            P(typeof(EFT.Hideout.HideoutAreaDefaultLevel), "Disable", nameof(Dirty));
            P(typeof(EFT.Hideout.HideoutArea), "UpdateVisibility", nameof(Dirty));
            P(typeof(TarkovApplication.HideoutController), "HideHideout", nameof(HidePostfix));
            P(typeof(EFT.Hideout.HideoutController), "EnergySupplyChanged", nameof(PowerPostfix));
            P(typeof(EFT.Hideout.HideoutArea), "SetLightingLevel", nameof(LevelPostfix));
            P(typeof(EFT.Hideout.HideoutCameraFlashlight), "SetState", nameof(FlashlightPostfix));
            P(typeof(TarkovApplication.HideoutController), "HideoutSelectedHandler", nameof(ShowPrefix), prefix: true);
            // customization items are new geometry: every InstallCustomization overload (debounced rebuild)
            try
            {
                foreach (MethodInfo m in typeof(EFT.Hideout.HideoutCustomizationController).GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (m.Name != "InstallCustomization") continue;
                    want++;
                    try { h.Patch(m, postfix: new HarmonyMethod(AccessTools.Method(typeof(RtHideout), nameof(CustomizationChanged)))); ok++; }
                    catch (Exception e) { warn?.Invoke("[hideout] hook InstallCustomization not installed (" + e.Message + "): use \"" + KeyRebuild + "\" after a change"); }
                }
            }
            catch (Exception e) { warn?.Invoke("[hideout] customization hooks not installed (" + e.Message + ")"); }
            RtModule.Log("[hideout] hooks installed: " + ok + " of " + want + " (area levels, lighting levels, garbage, area visibility, hide / show, customization, power, camera flashlight)");
        }

        // ------------------------------------------------------------------ probe (logged on every visit)
        private static bool _probeDone, _readyProbeDone;
        private static int _lastState = -1;
        private static Camera _probeCam;
        private static float _nextCamFind;

        /// RtModule.Update, every frame (also with ray tracing in the hideout off: the log then still shows how the hideout is
        /// lit). Cheap: one singleton read and a few bools per frame; the full probe runs once per hideout world and once
        /// when its scene is ready.
        internal static void ProbeTick()
        {
            try
            {
                if (!InHideout && RebuildNow != null && RebuildNow.Value) { RebuildNow.Value = false; RtModule.Log("[hideout] \"" + KeyRebuild + "\": not in the hideout (or ray tracing is off there), nothing to read again"); }
                GameWorld w = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
                bool hw = w is HideoutGameWorld;
                Camera cam = ProbeCam(hw);
                bool camOn = cam != null && cam.isActiveAndEnabled;
                bool mgr = false;
                try { mgr = EFT.CameraControl.CameraManager.Exist && EFT.CameraControl.CameraManager.Instance.IsActive; } catch (Exception) { }
                int state = (w == null ? 0 : hw ? 1 : 2) | (Hidden ? 4 : 0) | (camOn ? 8 : 0) | (mgr ? 16 : 0);
                if (state != _lastState)
                {
                    if (_lastState >= 0 && ((_lastState & 3) == 1 || hw))
                        RtModule.Log("[hideout] probe: " + (w == null ? "no GameWorld (menu)" : hw ? "hideout world" : "raid world " + Safe(() => w.LocationId))
                                     + ", hidden flag " + Hidden + ", FPS camera " + (cam == null ? "not found" : camOn ? "active" : "inactive")
                                     + ", CameraManager.IsActive " + mgr + " (frame " + Time.frameCount + ")");
                    _lastState = state;
                }
                if (hw && !_probeDone) { _probeDone = true; FullProbe(w, "hideout world seen"); }
                if (hw && !_readyProbeDone && RtScene.State == RtNative.SceneReady && InHideout) { _readyProbeDone = true; FullProbe(w, "hideout scene ready"); }
                if (!hw) { _probeDone = false; _readyProbeDone = false; }
            }
            catch (Exception e) { if (!_probeErr) { _probeErr = true; RtModule.Log("[hideout] probe failed: " + e.Message); } }
        }
        private static bool _probeErr;

        private static Camera ProbeCam(bool needed)
        {
            if (RtFrame.Cam != null) return RtFrame.Cam;
            if (_probeCam != null) return _probeCam;
            if (!needed || Time.unscaledTime < _nextCamFind) return null;
            _nextCamFind = Time.unscaledTime + 1f;   // allocates: at most once a second while in the hideout without a camera
            foreach (Camera c in Camera.allCameras) if (c != null && c.name == "FPS Camera") { _probeCam = c; break; }
            return _probeCam;
        }

        private static string Safe(Func<string> f) { try { return f() ?? "null"; } catch (Exception e) { return "(" + e.GetType().Name + ")"; } }

        private static void FullProbe(GameWorld w, string when)
        {
            var sb = new System.Text.StringBuilder(512);
            sb.Append("[hideout] probe (").Append(when).Append("): world ").Append(w.GetType().Name)
              .Append(", LocationId \"").Append(Safe(() => w.LocationId)).Append('"')
              .Append(", MainPlayer ").Append(Safe(() => w.MainPlayer != null ? w.MainPlayer.GetType().Name + " '" + w.MainPlayer.name + "'" : "null"))
              .Append(", Camera.main ").Append(Safe(() => Camera.main != null ? "'" + Camera.main.name + "'" : "null"))
              .Append(", AbstractGame ").Append(Safe(() => Singleton<AbstractGame>.Instantiated ? Singleton<AbstractGame>.Instance.GetType().Name + " " + Singleton<AbstractGame>.Instance.Status : "none"));
            RtModule.Log(sb.ToString());
            sb.Length = 0;
            int ambients = 0;
            foreach (AmbientLight a in Resources.FindObjectsOfTypeAll<AmbientLight>())
            {
                if (a == null || !(a.gameObject.scene.IsValid())) continue;
                ambients++;
                if (ambients <= 6)
                    sb.Append(ambients > 1 ? "; " : "").Append('\'').Append(a.gameObject.name).Append("' scene '").Append(a.gameObject.scene.name)
                      .Append("' active ").Append(a.gameObject.activeInHierarchy).Append(" enabled ").Append(a.enabled).Append(" blur ").Append(Safe(() => a.AmbientBlur.ToString("0.###")));
            }
            RtModule.Log("[hideout] probe: " + ambients + " AmbientLight(s)" + (ambients > 0 ? ": " + sb : " (expected: the game has no ambient pass here)"));
            string sky = "TOD_Sky " + Safe(() => TOD_Sky.Instantiated ? "instantiated" : "none")
                         + ", TODSkyProvider " + Safe(() => { ITODSky p = TODSkyProvider.Instance; return p is UnityEngine.Object o && o != null ? o.name : "none"; })
                         + ", RenderSettings.sun " + Safe(() => RenderSettings.sun != null ? "'" + RenderSettings.sun.name + "' " + RenderSettings.sun.type + " intensity " + RenderSettings.sun.intensity.ToString("0.###") : "null");
            int dir = 0, dirOn = 0;
            foreach (Light l in UnityEngine.Object.FindObjectsOfType<Light>()) if (l != null && l.type == LightType.Directional) { dir++; if (l.isActiveAndEnabled && l.intensity > 0f) dirOn++; }
            RtModule.Log("[hideout] probe: " + sky + "; " + dir + " active directional light(s), " + dirOn + " giving light");
            RtModule.Log("[hideout] probe: RenderSettings ambient mode " + Safe(() => RenderSettings.ambientMode.ToString()) + ", light " + Safe(() => RenderSettings.ambientLight.ToString())
                         + ", sky " + Safe(() => RenderSettings.ambientSkyColor.ToString()) + ", equator " + Safe(() => RenderSettings.ambientEquatorColor.ToString())
                         + ", ground " + Safe(() => RenderSettings.ambientGroundColor.ToString()) + ", intensity " + Safe(() => RenderSettings.ambientIntensity.ToString("0.###"))
                         + "; SH from " + (RtAmbient.SetShFrame < 0 ? "no SetSH yet this session" : "last SetSH at frame " + RtAmbient.SetShFrame + " (now " + Time.frameCount + ")")
                         + ", non-zero " + RtAmbient.ShNonZero() + " (sent as 0 here: row \"" + RtCalibMaps.RowOf("hideout", true).Name + "\")");
            Camera cam = ProbeCam(true);
            RtModule.Log("[hideout] probe: FPS camera " + (cam == null ? "not found" : "'" + cam.name + "' active " + cam.gameObject.activeInHierarchy + " enabled " + cam.enabled
                         + ", " + cam.pixelWidth + "x" + cam.pixelHeight + ", HDR " + cam.allowHDR + ", path " + cam.actualRenderingPath
                         + ", AmbientLight on it " + (cam.GetComponent<AmbientLight>() != null)) + "; hidden flag " + Hidden + ", ray tracing in the hideout "
                         + (Allowed ? "allowed" : "not allowed (" + ((Enable != null && !Enable.Value) ? "setting off" : Failed ? "error earlier" : !RtHost.NativeMatchFrame ? "ToastRT.dll without match-frame" : "?") + ")"));
        }

        // ------------------------------------------------------------------ overlay
        internal static string OverlayText()
        {
            if (!InHideout) return "";
            return (Hidden ? "in the background (menu, nothing drawn)" : "shown") + " · " + _entries.Count + " switchable parts in " + _chainObjs.Count
                   + " groups, " + _flips + " flips" + (Rebuilds > 0 ? " · " + Rebuilds + " rebuild(s)" : "")
                   + (_rebuildAt > 0f ? " · rebuild in " + Mathf.Max(0f, _rebuildAt - Time.realtimeSinceStartup).ToString("0.0") + " s" : "");
        }
    }
}
