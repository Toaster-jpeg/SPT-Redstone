// RtSrcFlares.cs - signal flares (rocket pistol / 26x75 rounds: white, red, green, yellow, acid green, blue) as dynamic lights
// (RtDynamicLights, kind Flare). They add bounce light only; the game keeps drawing the direct light.
//
// Hooks: postfix FlareCartridge.StartFlare() (the burn starts 1-2 s after the shot, when the effect prefab goes active)
// registers FlareShotEffectSelector._flareLight; prefix FlareCartridge.DestroyFlare() (DestroyImmediate of the cartridge at
// FlareLifetime, 20 s) unregisters it. A cartridge destroyed any other way is dropped by the registry itself, because its owner
// (the cartridge) becomes Unity-null.
// Each frame the registry reads (main thread, after the game's Update) the Light's position (it follows the flare as it rises
// and drifts), its colour (per round), its range (20 m for colours, 30 m for white) and the intensity as the game drives it:
// CullingLightObject.getMaxIntensityFinal() x IntensityMultiplier, where FlareShotEffectAnimator.Update writes
// IntensityMultiplier = fadeCurve(t) x LightIntensity every frame (white peaks at 1.75 x 0.97 x 2.5 = 4.2, colours at about 3.0;
// 0 at 95 % of the lifetime).
// Distance: the game's CullingLightObject fades the flare's direct light out between 15 and 30 m from the camera, and that is
// left as it is. The bounce light uses the unculled value (no camera-distance fade), so a flare lights the surfaces within its
// own range wherever the camera is, up to the dynamic reach ("Lamp range" + the flare's range): a flare over a valley 50 m away
// still lights the valley.
// Light shadows (RtDirect): every burning flare's Light is also kept in DirectLights, whatever "Flares in bounce" says.
// Setting "Flares in bounce" (RT: 6. Lamps, applies live). Logs one "[flares]" line per flare start and end.
using System;
using System.Collections.Generic;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace ToastRT
{
    internal static class RtSrcFlares
    {
        internal static ConfigEntry<bool> Enabled;
        private static AccessTools.FieldRef<EFT.FlareCartridge, GameObject> _effectRef;
        private static bool _ok;
        private static readonly Dictionary<int, Light> _byCartridge = new Dictionary<int, Light>();
        private static readonly Dictionary<int, UnityEngine.Object> _owners = new Dictionary<int, UnityEngine.Object>();
        private static readonly Dictionary<int, float> _started = new Dictionary<int, float>();
        internal static readonly FlareTracker<Light> Track = new FlareTracker<Light>(
            (id, l) => l != null && RtDynamicLights.Register(l, RtDynKind.Flare, OwnerOf(id)) != 0,
            l => !ReferenceEquals(l, null) && RtDynamicLights.Unregister(l));
        private static int _nStart, _nEnd;
        /// <summary>Light shadows: the Lights of the burning flares (RtDirect drops destroyed ones).</summary>
        internal static readonly List<Light> DirectLights = new List<Light>();
        private const int DirectMax = 16;

        private static UnityEngine.Object OwnerOf(int id) { UnityEngine.Object o; return _owners.TryGetValue(id, out o) ? o : null; }

        /// <summary>Called by RtModule: binds the setting and patches the two methods. Never throws.</summary>
        internal static void Install(Harmony h, ConfigFile cfg, Action<string> warn)
        {
            try
            {
                if (Enabled == null && cfg != null)
                    Enabled = cfg.Bind(RtLampsConfig.S6, "Flares in bounce", true, new ConfigDescription(
                        "Signal flares light up their surroundings in their colour while they fly, also further away than the game's own flare light reaches.",
                        null, new Redstone.ConfigurationManagerAttributes { Order = 548 }));
                Redstone.F12Menu.Apply(cfg);   // F12 menu layout for this late-bound row
                if (Enabled != null) Enabled.SettingChanged += (_, __) =>
                {
                    try { Track.SetEnabled(Enabled.Value); RtModule.Log("[flares] \"Flares in bounce\" " + (Enabled.Value ? "on" : "off") + ": " + Track.Registered + " of " + Track.Live + " live flares registered"); }
                    catch (Exception e) { RtModule.Log("[flares] setting change failed: " + e.Message); }
                };
                Track.SetEnabled(On);
                _effectRef = AccessTools.FieldRefAccess<EFT.FlareCartridge, GameObject>("_flareEffectPrefab");
                var start = AccessTools.DeclaredMethod(typeof(EFT.FlareCartridge), nameof(EFT.FlareCartridge.StartFlare), Type.EmptyTypes);
                var end = AccessTools.DeclaredMethod(typeof(EFT.FlareCartridge), nameof(EFT.FlareCartridge.DestroyFlare), Type.EmptyTypes);
                if (start == null || end == null) throw new MissingMethodException((start == null ? "FlareCartridge.StartFlare " : "") + (end == null ? "FlareCartridge.DestroyFlare" : ""));
                h.Patch(start, postfix: new HarmonyMethod(AccessTools.Method(typeof(RtSrcFlares), nameof(StartPostfix))));
                h.Patch(end, prefix: new HarmonyMethod(AccessTools.Method(typeof(RtSrcFlares), nameof(DestroyPrefix))));
                _ok = true;
                RtModule.Log("[flares] hooks installed (FlareCartridge.StartFlare / DestroyFlare); \"Flares in bounce\" " + (On ? "on" : "off"));
            }
            catch (Exception e) { warn?.Invoke("[flares] not installed (" + e.Message + "): flares add no bounce"); }
        }

        private static bool On => Enabled == null || Enabled.Value;

        private static void StartPostfix(EFT.FlareCartridge __instance)
        {
            try
            {
                if (!_ok || __instance == null) return;
                GameObject fx = _effectRef(__instance);
                if (fx == null) { RtModule.Log("[flares] start: no effect prefab on '" + __instance.name + "'"); return; }
                var sel = fx.GetComponent<Systems.Effects.FlareShotEffectSelector>();
                Light l = sel != null ? sel._flareLight : null;
                if (l == null) l = fx.GetComponentInChildren<Light>(true);
                if (l == null) { RtModule.Log("[flares] start: no Light in '" + fx.name + "'"); return; }
                int id = __instance.GetInstanceID();
                if (Track.Live > 0 && Track.Prune(x => x == null) > 0)
                    foreach (int k in new List<int>(_owners.Keys)) if (_owners[k] == null) { _owners.Remove(k); _started.Remove(k); }
                _owners[id] = __instance;
                _started[id] = Time.time;
                bool reg = Track.Start(id, l);
                if (!DirectLights.Contains(l)) { if (DirectLights.Count >= DirectMax) DirectLights.RemoveAt(0); DirectLights.Add(l); }
                _nStart++;
                CullingLightObject clo = l.GetComponent<CullingLightObject>();
                var anim = sel != null ? sel._flareAnimator : null;
                Camera cam = RtFrame.Cam;
                RtModule.Log("[flares] start #" + _nStart + " '" + __instance.name + "': light '" + l.name + "' colour " + l.color.ToString("F2") + ", range " + l.range.ToString("0.#")
                             + " m, intensity " + (clo != null ? clo.getMaxIntensityFinal().ToString("0.00") + " x " + clo.IntensityMultiplier.ToString("0.00") + " (CLO" + (anim != null && ReferenceEquals(anim._cullingLightObject, clo) ? " = animator's" : anim != null ? " != animator's " + (anim._cullingLightObject != null ? anim._cullingLightObject.name : "null") : "") + ")" : l.intensity.ToString("0.00") + " (no CLO)")
                             + ", at " + l.transform.position.ToString("F1") + (cam != null ? ", " + Vector3.Distance(cam.transform.position, l.transform.position).ToString("0") + " m from the camera" : "")
                             + "; " + (reg ? "registered" : On ? "not registered (pool full)" : "not registered (\"Flares in bounce\" off)") + "; live flares " + Track.Live);
            }
            catch (Exception e) { RtModule.Log("[flares] start postfix failed (the game is not affected): " + e.Message); }
        }

        private static void DestroyPrefix(EFT.FlareCartridge __instance)
        {
            try
            {
                if (ReferenceEquals(__instance, null)) return;
                int id = __instance.GetInstanceID();
                float t0;
                bool had = _started.TryGetValue(id, out t0);
                Light dl = Track.Get(id);
                if (!ReferenceEquals(dl, null)) DirectLights.Remove(dl);
                Track.End(id);
                _owners.Remove(id); _started.Remove(id);
                if (had) { _nEnd++; RtModule.Log("[flares] end #" + _nEnd + " after " + (Time.time - t0).ToString("0.0") + " s; live flares " + Track.Live + "; registry " + RtDynamicLights.Registered + " registered"); }
            }
            catch (Exception e) { RtModule.Log("[flares] destroy prefix failed (the game is not affected): " + e.Message); }
        }
    }

    /// <summary>Bookkeeping for flares: live flares by cartridge id and whether each is registered, following the setting.
    /// Generic so the offline tests can drive it with fake lights.</summary>
    internal sealed class FlareTracker<TL> where TL : class
    {
        private readonly Func<int, TL, bool> _register;
        private readonly Func<TL, bool> _unregister;
        private readonly Dictionary<int, TL> _live = new Dictionary<int, TL>();
        private readonly HashSet<int> _reg = new HashSet<int>();
        private bool _on = true;

        internal FlareTracker(Func<int, TL, bool> register, Func<TL, bool> unregister) { _register = register; _unregister = unregister; }

        internal int Live => _live.Count;
        internal int Registered => _reg.Count;

        /// <summary>The light of a live flare, or null.</summary>
        internal TL Get(int id) { TL l; return _live.TryGetValue(id, out l) ? l : null; }

        /// <summary>A flare started burning. Returns true when it is registered now.</summary>
        internal bool Start(int id, TL light)
        {
            if (light == null) return false;
            TL old;
            if (_live.TryGetValue(id, out old) && !ReferenceEquals(old, light) && _reg.Remove(id)) _unregister(old);
            _live[id] = light;
            if (!_on) return false;
            if (_register(id, light)) { _reg.Add(id); return true; }
            return false;
        }

        /// <summary>A flare ends (DestroyFlare). Returns true when it was known.</summary>
        internal bool End(int id)
        {
            TL l;
            if (!_live.TryGetValue(id, out l)) return false;
            _live.Remove(id);
            if (_reg.Remove(id)) _unregister(l);
            return true;
        }

        /// <summary>Forget flares whose light is gone without a DestroyFlare (raid end): the registry already dropped them.</summary>
        internal int Prune(Func<TL, bool> dead)
        {
            List<int> rm = null;
            foreach (var kv in _live) if (dead(kv.Value)) (rm ?? (rm = new List<int>())).Add(kv.Key);
            if (rm == null) return 0;
            foreach (int id in rm) { _live.Remove(id); _reg.Remove(id); }
            return rm.Count;
        }

        /// <summary>The setting: off = every live flare unregistered (kept as live), on = registered again.</summary>
        internal void SetEnabled(bool on)
        {
            _on = on;
            foreach (var kv in _live)
            {
                bool r = _reg.Contains(kv.Key);
                if (on && !r) { if (_register(kv.Key, kv.Value)) _reg.Add(kv.Key); }
                else if (!on && r) _unregister(kv.Value);
            }
            if (!on) _reg.Clear();
        }
    }
}
