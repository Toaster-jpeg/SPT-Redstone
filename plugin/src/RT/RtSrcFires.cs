// RtSrcFires.cs - fires, candles, gas lamps and garlands that the raid-start lamp gather missed (1.4), as
// dynamic lights of kind Fire (gas lamps, candles, flickering fires) or Switchable (garlands). Bounce light only, like the lamps.
//
// Why: RtLamps gathers every map Light once per raid (READY), including fires and gas lamps, and reads their flicker. What it cannot
// see is a light that is not in the scenes at that moment or sits under an inactive object no LampController can switch on: a
// CandleSwitcher switches its own GameObject (SmartEnable), a GasLamp animates its lights' intensity, fires come and go with
// prefabs. Those are covered here, and only those: every Light already in the lamp table (RtLamps.LampIndexOfLight) is left to the
// lamps, so nothing is counted twice; when the lamp table is rebuilt (RtLamps.Generation changes: the hideout's rebuild), every
// light registered here is checked again and dropped if the lamps have it now.
// Sources (no scene scan):
//   - FlickerSystem: the game's live list of every enabled Flicker (Singleton<IComponentSystem<Flicker>> = FlickerSystem, protected
//     ComponentSystem.Components). Each LightFlicker's Light is looked at, SliceN per frame, a full pass at most every SweepSeconds.
//   - Switch events: postfixes on GasLamp.Switch(EState), CandleSwitcher.Switch(EState) / TurnOn() / TurnOff(), GarlandSwitcher
//     .Switch(EState): the switcher's Lights (inactive ones too) are looked at on the edge, so a candle lit later joins at once.
// Kept per Light (Keep): point / spot, not infrared, not in the lamp table, not under a Player, a LootItem or a Camera (tactical
// lights and corpses: RtSrcTactical), no fake-GI fill (DynamicFakeGI / SpotLightFakeGI) on its GameObject. The registry reads the
// Light every frame (enabled, intensity incl. the flicker, colour, position) and frees it when the Light or its owner is destroyed.
// While the lamp table is not complete (RtLamps.AreaReady false) nothing is registered (switchers wait in a small queue).
// Setting "Fires, candles and gas lamps" (RT: 6. Lamps, default on, live). Log: one "[fires]" census line per full sweep that found
// something new (at most every 10 s) and one per switch event that registered a light.
using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace ToastRT
{
    internal static class RtSrcFires
    {
        internal const byte Ok = 0, SkipType = 1, SkipIr = 2, SkipLamp = 3, SkipHeld = 4, SkipFake = 5, SkipCount = 6;
        internal const int SliceN = 64;
        internal const float SweepSeconds = 2f;

        /// <summary>Which Light is registered here (pure function, covered by test/Lights14Test.cs).</summary>
        internal static byte Keep(bool spotOrPoint, bool ir, bool inLampTable, bool held, bool fakeGi) =>
            !spotOrPoint ? SkipType : ir ? SkipIr : inLampTable ? SkipLamp : held ? SkipHeld : fakeGi ? SkipFake : Ok;

        private static readonly Dictionary<int, Light> _reg = new Dictionary<int, Light>();   // Light instance id -> Light (registered here)
        private static readonly HashSet<int> _seen = new HashSet<int>();                     // Light ids already judged (this table generation)
        private static readonly List<UnityEngine.Object> _pending = new List<UnityEngine.Object>();
        private static readonly List<Light> _tmp = new List<Light>();
        private static readonly int[] _skip = new int[SkipCount];
        private static AccessTools.FieldRef<ComponentSystem<EFT.Visual.Flicker, EFT.Visual.FlickerSystem>, List<EFT.Visual.Flicker>> _componentsRef;
        private static bool _ok, _settingHooked, _sysFailed;
        private static int _gen = int.MinValue, _cursor, _newSinceLog, _eventsReg;
        private static float _nextPass, _lastLog = -100f;

        internal static int RegisteredCount => _reg.Count;
        private static bool On => RtLampsConfig.Fires == null || RtLampsConfig.Fires.Value;

        internal static void Install(Harmony h, Action<string> warn)
        {
            int ok = 0, want = 0;
            void P(Type t, string name, Type[] args, string post)
            {
                want++;
                try
                {
                    var m = AccessTools.DeclaredMethod(t, name, args);
                    if (m == null) throw new MissingMethodException(t.Name + "." + name);
                    h.Patch(m, postfix: new HarmonyMethod(AccessTools.Method(typeof(RtSrcFires), post)));
                    ok++;
                }
                catch (Exception e) { warn?.Invoke("[fires] hook " + t.Name + "." + name + " not installed (" + e.Message + "): the sweep covers it"); }
            }
            var es = new[] { typeof(EFT.Interactive.Turnable.EState) };
            P(typeof(EFT.Interactive.GasLamp), "Switch", es, nameof(SwitchPostfix));
            P(typeof(EFT.Interactive.CandleSwitcher), "Switch", es, nameof(SwitchPostfix));
            P(typeof(EFT.Interactive.CandleSwitcher), "TurnOn", Type.EmptyTypes, nameof(SwitchPostfix));
            P(typeof(EFT.Interactive.CandleSwitcher), "TurnOff", Type.EmptyTypes, nameof(SwitchPostfix));
            P(typeof(EFT.Interactive.GarlandSwitcher), "Switch", es, nameof(SwitchPostfix));
            try { _componentsRef = AccessTools.FieldRefAccess<ComponentSystem<EFT.Visual.Flicker, EFT.Visual.FlickerSystem>, List<EFT.Visual.Flicker>>("Components"); }
            catch (Exception e) { _sysFailed = true; warn?.Invoke("[fires] FlickerSystem list not reachable (" + e.Message + "): flickering fires only through switch events"); }
            _ok = true;
            if (!_settingHooked && RtLampsConfig.Fires != null)
            {
                _settingHooked = true;
                RtLampsConfig.Fires.SettingChanged += (_, __) => { try { OnSetting(); } catch (Exception e) { RtModule.Log("[fires] setting change failed: " + e.Message); } };
            }
            RtModule.Log("[fires] hooks installed: " + ok + " of " + want + " (GasLamp / CandleSwitcher / GarlandSwitcher), FlickerSystem sweep "
                         + (_sysFailed ? "off" : "every " + SweepSeconds.ToString("0") + " s") + "; \"Fires, candles and gas lamps\" " + (On ? "on" : "off"));
        }

        private static void OnSetting()
        {
            if (!On) { int n = DropAll(); RtModule.Log("[fires] off: " + n + " light(s) unregistered"); return; }
            _seen.Clear(); _cursor = 0; _nextPass = 0f;   // judge everything again
            RtModule.Log("[fires] on: the next sweep registers the missed lights again");
        }

        /// <summary>Everything registered here dropped (setting off, raid end).</summary>
        internal static int DropAll()
        {
            int n = 0;
            foreach (var kv in _reg) if (RtDynamicLights.Unregister(kv.Value)) n++;
            _reg.Clear(); _seen.Clear(); _pending.Clear(); _cursor = 0;
            return n;
        }

        private static void SwitchPostfix(Component __instance)
        {
            try
            {
                if (!_ok || __instance == null || !On) return;
                if (!RtLamps.AreaReady) { if (_pending.Count < 256 && !_pending.Contains(__instance)) _pending.Add(__instance); return; }
                int n = TakeSwitcher(__instance);
                if (n > 0 && _eventsReg++ < 40)
                    RtModule.Log("[fires] " + __instance.GetType().Name + " '" + __instance.name + "' switched: " + n + " missed light(s) registered; " + _reg.Count + " here in all");
            }
            catch (Exception e) { Once("switch", e); }
        }

        private static int TakeSwitcher(Component c)
        {
            _tmp.Clear();
            c.GetComponentsInChildren(true, _tmp);
            RtDynKind kind = c is EFT.Interactive.GarlandSwitcher ? RtDynKind.Switchable : RtDynKind.Fire;
            int n = 0;
            for (int i = 0; i < _tmp.Count; i++) if (Take(_tmp[i], kind, c, true)) n++;
            if (_tmp.Count > 0) RtLamps.Hot(_tmp.ToArray(), 3f);   // 1.4 (RtLamps.Hot): the lamp table's own lights of this switcher follow its fade at once
            _tmp.Clear();
            return n;
        }

        /// <summary>Judges one Light (once per table generation unless `again`) and registers it when kept. True = registered now.</summary>
        private static bool Take(Light l, RtDynKind kind, UnityEngine.Object owner, bool again)
        {
            if (l == null) return false;
            int id = l.GetInstanceID();
            if (_reg.ContainsKey(id)) return false;
            if (!again && !_seen.Add(id)) return false;
            if (again) _seen.Add(id);
            GameObject go = l.gameObject;
            LightType t = l.type;
            byte k = Keep(t == LightType.Point || t == LightType.Spot, RtDirect.IsIr(l.color), RtLamps.LampIndexOfLight(l) >= 0,
                          go.GetComponentInParent<EFT.Player>(true) != null || go.GetComponentInParent<EFT.Interactive.LootItem>(true) != null
                          || go.GetComponentInParent<Camera>(true) != null,
                          go.GetComponent<DynamicFakeGI>() != null || go.GetComponent<SpotLightFakeGI>() != null);
            _skip[k]++;
            if (k != Ok) return false;
            if (RtDynamicLights.Register(l, kind, owner) == 0) return false;
            _reg[id] = l;
            _newSinceLog++;
            return true;
        }

        /// <summary>RtDynamicLights.Frame (once per drawn frame): the lamp-table generation check, the queued switchers, and a slice
        /// of the FlickerSystem sweep. A steady frame between sweeps costs two compares.</summary>
        internal static void Tick()
        {
            if (!_ok || !On || !RtLamps.AreaReady) return;
            if (RtLamps.Generation != _gen) Regenerate();
            if (_pending.Count > 0)
            {
                for (int i = 0; i < _pending.Count; i++) { var c = _pending[i] as Component; if (c != null) TakeSwitcher(c); }
                _pending.Clear();
            }
            if (_sysFailed || _componentsRef == null) return;
            float now = Time.unscaledTime;
            if (_cursor == 0 && now < _nextPass) return;
            List<EFT.Visual.Flicker> list = FlickerList();
            if (list == null) { _nextPass = now + SweepSeconds; return; }
            int end = Mathf.Min(_cursor + SliceN, list.Count);
            for (int i = _cursor; i < end; i++)
            {
                var lf = list[i] as EFT.Visual.LightFlicker;
                if (lf != null) Take(lf._light, RtDynKind.Fire, lf, false);
            }
            _cursor = end;
            if (_cursor < list.Count) return;
            _cursor = 0; _nextPass = now + SweepSeconds;
            if (_newSinceLog > 0 && now - _lastLog >= 10f)
            {
                _lastLog = now;
                RtModule.Log("[fires] sweep of " + list.Count + " flickers: " + _newSinceLog + " missed light(s) registered, " + _reg.Count + " here in all; left out so far: "
                             + _skip[SkipLamp] + " already lamps, " + _skip[SkipHeld] + " held / loot / camera, " + _skip[SkipType] + " not point / spot, "
                             + _skip[SkipIr] + " infrared, " + _skip[SkipFake] + " fake-GI fills");
                _newSinceLog = 0;
            }
        }

        private static List<EFT.Visual.Flicker> FlickerList()
        {
            try
            {
                var sys = Comfort.Common.Singleton<IComponentSystem<EFT.Visual.Flicker>>.Instance as ComponentSystem<EFT.Visual.Flicker, EFT.Visual.FlickerSystem>;
                return sys != null ? _componentsRef(sys) : null;
            }
            catch (Exception) { return null; }
        }

        /// <summary>The lamp table was (re)built: lights the lamps have now leave the registry; everything is judged again.</summary>
        private static void Regenerate()
        {
            _gen = RtLamps.Generation;
            List<int> drop = null;
            foreach (var kv in _reg)
                if (kv.Value == null || RtLamps.LampIndexOfLight(kv.Value) >= 0) (drop ?? (drop = new List<int>())).Add(kv.Key);
            if (drop != null) foreach (int id in drop) { Light l = _reg[id]; if (!ReferenceEquals(l, null)) RtDynamicLights.Unregister(l); _reg.Remove(id); }
            _seen.Clear(); _cursor = 0; _nextPass = 0f;
            if (drop != null) RtModule.Log("[fires] lamp table rebuilt: " + drop.Count + " light(s) handed back to the lamps");
        }

        /// <summary>Raid end (RtDynamicLights.Clear already dropped every registration).</summary>
        internal static void EndRaid() { _reg.Clear(); _seen.Clear(); _pending.Clear(); _cursor = 0; _nextPass = 0f; Array.Clear(_skip, 0, SkipCount); }

        private static bool _errLogged;
        private static void Once(string where, Exception e)
        {
            if (_errLogged) return;
            _errLogged = true;
            RtModule.Log("[fires] error in the " + where + " postfix (logged once, the game is not affected): " + e);
        }
    }
}
