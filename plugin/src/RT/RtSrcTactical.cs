// RtSrcTactical.cs - flashlights, weapon lights and helmet lights of every player, bot, dropped weapon and corpse as dynamic
// lights (RtDynamicLights, kind TacticalDevice). Bounce light only; the game keeps the direct light and its shadows.
//
// Hooks: postfixes on TacticalComboVisualController.Init() (Awake: devices that are already on when the model is built) and
// UpdateBeams(bool isYourPlayer), the single place every path ends in (weapon Firearms.UpdateBeams /
// FirearmController.SetLightsState, helmet CG_SwitchHeadLightsAnimation / OnHelmetViewChange, item spawn ObjectsFactory, observed
// players, and Fika's LightStatesPacket / HeadLightsPacket through those). Nothing runs per frame here: UpdateBeams switches the
// "mode_00N" GameObjects, and the registry reads the registered Lights every frame (position, axis, cone, colour, and the unculled
// intensity = CullingLightObject max x IntensityMultiplier, the game's culling multiplier) and drops a Light by itself when the
// Light or its controller is destroyed.
//   - A Light is registered while its beam is on (the Light is enabled and every GameObject between it and the controller is
//     active, i.e. its mode_00N is selected) and unregistered when the beam goes off. The outer hierarchy (weapon on the back,
//     pooled model) is covered by the registry's per-frame isActiveAndEnabled check.
//   - Skipped for good (per Light, decided once per controller Init): IR illuminators (an IkLight on or above the Light, or pointing
//     at it; the game shows them only through night vision), laser dots ("laserBeamLight" under a LaserBeam), tiny indicator points
//     (range < 1 m), and anything that is not a spot or point light.
//   - The local player's own lights are pinned: the dynamic top-N never evicts them. "Own" means isYourPlayer from the weapon path,
//     or the controller sits under the local player (helmet lights arrive with isYourPlayer false).
// 1.4: IR illuminators join while the local player's night vision is on (CameraManager.NightVision.On, the flag EFT.Visual
//   .IkLight itself reads in its Camera.onPreCull to give the light its stored intensity, else 0). NvTick (once per drawn frame,
//   from the registry's frame step) watches the edge and re-syncs every device; an IR light is registered only while NV is on, is a
//   spot or point of at least MinRange and is not a laser dot. Their light shadows (RtDirect) stay off. Setting "IR lights under night
//   vision" (RT: 6. Lamps, default on, needs "Flashlights in bounce").
// Setting "Flashlights in bounce" (RT: 6. Lamps, applies live): off unregisters every tactical light, on re-syncs from the beams'
// current state. Log: the first registrations in detail, then a "[tactical]" summary at most every 10 s (on events); per-frame
// registered / on / selected counts per kind are in the 10 s "[lamps] ... dynamic:" line (RtDynamicLights.StatsText).
using System;
using System.Collections.Generic;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace ToastRT
{
    internal static class RtSrcTactical
    {
        internal const byte Ok = 0, SkipIr = 1, SkipLaser = 2, SkipSmall = 3, SkipType = 4;
        internal const float MinRange = 1f;          // indicator points are 0.005-0.01 m, laser dot lights 0.2 m
        private const int DetailLines = 40;

        internal static ConfigEntry<bool> Enabled;
        private static AccessTools.FieldRef<TacticalComboVisualController, Light[]> _lightsRef;
        private static bool _ok;

        private sealed class Entry
        {
            public TacticalComboVisualController c;
            public Light[] lights;
            public byte[] skip;
            public byte[] skipNv;       // skip while night vision is on: usable IR illuminators are Ok (1.4)
            public int regN;            // lights of this controller registered now
            public bool own;
        }
        private static readonly Dictionary<int, Entry> _entries = new Dictionary<int, Entry>();
        private static int _sinceprune;

        // stats (log)
        private static int _events, _onEv, _offEv, _detail, _regTotal, _ownTotal, _nIr, _nLaser, _nSmall;
        private static float _lastLog = -100f;

        // ============================================================================================ install
        /// <summary>Called by RtModule: binds the setting and patches the two methods. Never throws.</summary>
        internal static void Install(Harmony h, ConfigFile cfg, Action<string> warn)
        {
            try
            {
                if (Enabled == null && cfg != null)
                    Enabled = cfg.Bind(RtLampsConfig.S6, "Flashlights in bounce", true, new ConfigDescription(
                        "Flashlights, weapon lights and helmet lights (yours, other players' and bots') light up their surroundings with bounce light. Infrared lights and lasers are left out.",
                        null, new Redstone.ConfigurationManagerAttributes { Order = 549 }));
                Redstone.F12Menu.Apply(cfg);   // F12 menu layout for this late-bound row
                if (Enabled != null) Enabled.SettingChanged += (_, __) => { try { ResyncAll(); } catch (Exception e) { RtModule.Log("[tactical] resync failed: " + e.Message); } };
                _lightsRef = AccessTools.FieldRefAccess<TacticalComboVisualController, Light[]>("_lights");
                var init = AccessTools.DeclaredMethod(typeof(TacticalComboVisualController), nameof(TacticalComboVisualController.Init), Type.EmptyTypes);
                var beams = AccessTools.DeclaredMethod(typeof(TacticalComboVisualController), nameof(TacticalComboVisualController.UpdateBeams), new[] { typeof(bool) });
                if (init == null || beams == null) throw new MissingMethodException((init == null ? "TacticalComboVisualController.Init " : "") + (beams == null ? "UpdateBeams(bool)" : ""));
                h.Patch(init, postfix: new HarmonyMethod(AccessTools.Method(typeof(RtSrcTactical), nameof(InitPostfix))));
                h.Patch(beams, postfix: new HarmonyMethod(AccessTools.Method(typeof(RtSrcTactical), nameof(BeamsPostfix))));
                _ok = true;
                RtModule.Log("[tactical] hooks installed (TacticalComboVisualController.Init / UpdateBeams); \"Flashlights in bounce\" " + (On ? "on" : "off"));
            }
            catch (Exception e) { warn?.Invoke("[tactical] not installed (" + e.Message + "): flashlights add no bounce"); }
        }

        private static bool On => Enabled == null || Enabled.Value;

        private static void InitPostfix(TacticalComboVisualController __instance)
        {
            try { Sync(__instance, false, true); } catch (Exception e) { Once("init", e); }
        }

        private static void BeamsPostfix(TacticalComboVisualController __instance, bool isYourPlayer)
        {
            try { Sync(__instance, isYourPlayer, false); } catch (Exception e) { Once("UpdateBeams", e); }
        }

        private static bool _errLogged;
        private static void Once(string where, Exception e)
        {
            if (_errLogged) return;
            _errLogged = true;
            RtModule.Log("[tactical] error in " + where + " postfix (logged once, the game is not affected): " + e);
        }

        // ============================================================================================ per event
        private static void Sync(TacticalComboVisualController c, bool isYourPlayer, bool rebuild)
        {
            if (!_ok || c == null) return;
            int id = c.GetInstanceID();
            Light[] ls = _lightsRef(c);
            Entry e;
            if (!_entries.TryGetValue(id, out e) || rebuild || !ReferenceEquals(e.lights, ls) || !ReferenceEquals(e.c, c))
            {
                int before = e != null ? e.regN : 0;
                e = Build(c, ls);
                e.regN = before;
                _entries[id] = e;
                if (++_sinceprune >= 64) { _sinceprune = 0; Prune(); }
            }
            e.own = isYourPlayer || IsLocal(c);
            Apply(e);
        }

        private static Entry Build(TacticalComboVisualController c, Light[] ls)
        {
            var e = new Entry { c = c, lights = ls ?? new Light[0] };
            e.skip = new byte[e.lights.Length];
            e.skipNv = new byte[e.lights.Length];
            EFT.Visual.IkLight[] iks = c.GetComponentsInChildren<EFT.Visual.IkLight>(true);
            for (int i = 0; i < e.lights.Length; i++)
            {
                Light l = e.lights[i];
                if (l == null) { e.skip[i] = SkipType; continue; }
                bool ir = false;
                for (int k = 0; k < iks.Length && !ir; k++)
                    ir = iks[k] != null && (ReferenceEquals(iks[k].Light, l) || l.transform.IsChildOf(iks[k].transform));
                bool laser = l.name == "laserBeamLight" || l.GetComponentInParent<LaserBeam>(true) != null;
                LightType t = l.type;
                e.skip[i] = Classify(t == LightType.Spot || t == LightType.Point, l.range, ir, laser);
                e.skipNv[i] = NvClass(e.skip[i], t == LightType.Spot || t == LightType.Point, l.range, laser);
                if (e.skip[i] == SkipIr) _nIr++; else if (e.skip[i] == SkipLaser) _nLaser++; else if (e.skip[i] == SkipSmall) _nSmall++;
            }
            return e;
        }

        /// <summary>Which lights of a device take part in the bounce light (pure function, covered by offline tests).</summary>
        internal static byte Classify(bool spotOrPoint, float range, bool ir, bool laser) =>
            !spotOrPoint ? SkipType : ir ? SkipIr : laser ? SkipLaser : !(range >= MinRange) ? SkipSmall : Ok;

        /// <summary>1.4: the class while night vision is on: an IR light that is a spot / point of at least MinRange and not a laser
        /// dot takes part (Ok); every other class is unchanged (pure function, covered by test/Lights14Test.cs).</summary>
        internal static byte NvClass(byte skip, bool spotOrPoint, float range, bool laser) =>
            skip == SkipIr && spotOrPoint && !laser && range >= MinRange ? Ok : skip;

        // ---- night vision edge (1.4)
        private static bool _nv, _nvHooked;
        internal static bool NvActive => _nv;
        private static bool IrOn => _nv && RtFrame.B(RtLampsConfig.IrUnderNv, true);
        private static int _nvEdges;

        /// <summary>RtDynamicLights.Frame, once per drawn frame: the local player's night vision state; on an edge every device is
        /// synced again (IR lights in or out). Two property reads on a steady frame.</summary>
        internal static void NvTick()
        {
            if (!_ok) return;
            if (!_nvHooked && RtLampsConfig.IrUnderNv != null)
            {
                _nvHooked = true;
                RtLampsConfig.IrUnderNv.SettingChanged += (_, __) => { try { if (_nv) ResyncAll(); } catch (Exception) { } };
            }
            bool nv = false;
            try
            {
                if (EFT.CameraControl.CameraManager.Exist)
                {
                    var n = EFT.CameraControl.CameraManager.Instance.NightVision;
                    nv = n != null && n.On;
                }
            }
            catch (Exception) { nv = false; }
            if (nv == _nv) return;
            _nv = nv;
            _nvEdges++;
            if (_entries.Count > 0 && RtFrame.B(RtLampsConfig.IrUnderNv, true)) ResyncAll();
            else if (_nvEdges <= 20) RtModule.Log("[tactical] night vision " + (nv ? "on" : "off"));
        }

        // ---- light shadows (RtDirect, ray-traced shadows of the game's direct light): every light whose beam is on, with its owner
        //      flag, whatever "Flashlights in bounce" says. Kept per event (no per-frame scan); RtDirect drops destroyed lights.
        internal static readonly List<Light> DirectBeams = new List<Light>();
        internal static readonly List<bool> DirectOwn = new List<bool>();
        // Who holds each beam, re-read when the light's hierarchy root changes (a dropped / death-dropped weapon is
        // its own root). RtDirect's "gap at held lights" applies only while a LIVING character holds the light: the game keeps a dead
        // bot's light on (Player.OnDead / DropItemDead never touch it) and the corpse lies on it, so the corpse must shadow it.
        private static readonly List<Transform> _beamRoot = new List<Transform>();
        private static readonly List<EFT.Player> _beamHolder = new List<EFT.Player>();
        private static void TrackBeams(Entry e)
        {
            for (int i = DirectBeams.Count - 1; i >= 0; i--)
                if (DirectBeams[i] == null || Array.IndexOf(e.lights, DirectBeams[i]) >= 0) RemoveBeam(i);
            for (int i = 0; i < e.lights.Length; i++)
            {
                Light l = e.lights[i];
                if (l != null && e.skip[i] == Ok && BeamOn(l)) { DirectBeams.Add(l); DirectOwn.Add(e.own); _beamRoot.Add(null); _beamHolder.Add(null); }
            }
        }
        internal static void RemoveBeam(int i) { DirectBeams.RemoveAt(i); DirectOwn.RemoveAt(i); _beamRoot.RemoveAt(i); _beamHolder.RemoveAt(i); }

        /// <summary>RtDirect, per frame per beam: is beam j held by a living character (the light under that character's transform
        /// and its health controller alive)? A transform.root read per call; GetComponentInParent only when the root changed.</summary>
        internal static bool HeldByLiving(int j)
        {
            Light l = DirectBeams[j];
            Transform root = l.transform.root;
            if (!ReferenceEquals(root, _beamRoot[j])) { _beamRoot[j] = root; _beamHolder[j] = l.GetComponentInParent<EFT.Player>(); }
            EFT.Player p = _beamHolder[j];
            bool alive = true;
            if (p != null) { try { var hc = p.HealthController; alive = hc == null || hc.IsAlive; } catch (Exception) { alive = true; } }
            return LivingHolder(p != null, alive);
        }

        /// <summary>Pure: a light counts as held (gets the gap) only with a holder that is alive (covered by test/DirectTest.cs).</summary>
        internal static bool LivingHolder(bool hasHolder, bool holderAlive) => hasHolder && holderAlive;
        // ---- end light shadows

        private static void Apply(Entry e)
        {
            _stop = e.c.transform; _owner = e.c;
            TrackBeams(e);   // RtDirect
            int changes;
            int n = SyncCore(e.lights, IrOn && e.skipNv != null ? e.skipNv : e.skip, On, e.own, BeamOnD, RegisterD, UnregisterD, out changes);
            _regTotal += n - e.regN;
            if (e.own) _ownTotal += n - e.regN;
            e.regN = n;
            if (changes == 0) return;
            _events++;
            if (n > 0) _onEv++; else _offEv++;
            if (_detail < DetailLines && n > 0) { _detail++; Detail(e); }
            float now = Time.unscaledTime;
            if (now - _lastLog >= 10f) { _lastLog = now; RtModule.Log(StatsText()); }
        }

        /// <summary>The register / unregister decision for one device (generic so the offline tests can drive it with fake lights).
        /// Returns how many of its lights are registered after the call; `changes` = registrations + unregistrations made.</summary>
        internal static int SyncCore<TL>(TL[] lights, byte[] skip, bool enabled, bool pinned, Func<TL, bool> beamOn,
                                         Func<TL, bool, bool> register, Func<TL, bool> unregister, out int changes) where TL : class
        {
            int n = 0; changes = 0;
            for (int i = 0; i < lights.Length; i++)
            {
                TL l = lights[i];
                if (l == null) continue;
                bool want = enabled && skip[i] == Ok && beamOn(l);
                if (want) { if (register(l, pinned)) { n++; changes++; } }
                else if (unregister(l)) changes++;
            }
            return n;
        }

        // the Unity side of SyncCore (static delegates: no allocation per event)
        private static Transform _stop; private static TacticalComboVisualController _owner;
        private static readonly Func<Light, bool> BeamOnD = BeamOn;
        private static readonly Func<Light, bool, bool> RegisterD = (l, pin) => l != null && RtDynamicLights.Register(l, RtDynKind.TacticalDevice, _owner, 1f, pin) != 0;
        private static readonly Func<Light, bool> UnregisterD = l => RtDynamicLights.Unregister(l);

        /// <summary>True when the beam of this Light is on: the Light is enabled and every GameObject from it up to (not including)
        /// the controller is active, i.e. its mode_00N is the selected one (UpdateBeams), regardless of the outer hierarchy.</summary>
        private static bool BeamOn(Light l)
        {
            if (l == null || !l.enabled) return false;
            for (Transform t = l.transform; t != null && !ReferenceEquals(t, _stop); t = t.parent)
                if (!t.gameObject.activeSelf) return false;
            return true;
        }

        private static bool IsLocal(TacticalComboVisualController c)
        {
            EFT.Player p = c.GetComponentInParent<EFT.Player>();
            return p != null && p.IsYourPlayer;
        }

        private static void Prune()
        {
            List<int> dead = null;
            foreach (var kv in _entries) if (kv.Value.c == null) (dead ?? (dead = new List<int>())).Add(kv.Key);
            if (dead == null) return;
            foreach (int k in dead) { _regTotal -= _entries[k].regN; if (_entries[k].own) _ownTotal -= _entries[k].regN; _entries.Remove(k); }
        }

        private static void ResyncAll()
        {
            Prune();
            foreach (var e in _entries.Values) if (e.c != null) Apply(e);
            RtModule.Log("[tactical] \"Flashlights in bounce\" " + (On ? "on" : "off") + (IrOn ? ", night vision on: IR lights in" : "") + ": " + StatsText());
        }

        // ============================================================================================ log
        private static void Detail(Entry e)
        {
            for (int i = 0; i < e.lights.Length; i++)
            {
                Light l = e.lights[i];
                if (l == null || e.skip[i] != Ok || !BeamOn(l)) continue;   // _stop = this controller (set by Apply)
                CullingLightObject clo = l.GetComponent<CullingLightObject>();
                float I = clo != null && clo.enabled ? clo.getMaxIntensityFinal() * clo.IntensityMultiplier : l.intensity;
                Transform root = e.c.transform.root;
                RtModule.Log("[tactical] on: '" + e.c.name + "' / '" + l.name + "' under '" + (root != null ? root.name : "?") + "'" + (e.own ? " (OWN, pinned)" : "")
                             + ": " + l.type + " " + l.range.ToString("0.#") + " m" + (l.type == LightType.Spot ? " " + l.spotAngle.ToString("0") + " deg" : "")
                             + ", intensity " + I.ToString("0.00") + (clo != null ? " (CLO max " + clo.getMaxIntensityFinal().ToString("0.00") + " x " + clo.IntensityMultiplier.ToString("0.00") + ")" : " (no CLO)")
                             + ", colour " + l.color.ToString("F2") + ", shadows " + l.shadows);
            }
        }

        internal static string StatsText()
        {
            int ctrl = 0; foreach (var e in _entries.Values) if (e.regN > 0) ctrl++;
            return "[tactical] " + _regTotal + " lights registered (" + _ownTotal + " own, pinned) on " + ctrl + " of " + _entries.Count + " devices; "
                   + _events + " beam events (" + _onEv + " on, " + _offEv + " off); left out: " + _nIr + " IR, " + _nLaser + " laser, " + _nSmall + " indicator"
                   + "; registry: " + RtDynamicLights.Registered + " registered, " + RtDynamicLights.OnCount + " on";
        }
    }
}
