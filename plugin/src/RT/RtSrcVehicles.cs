// RtSrcVehicles.cs - lights of the vehicles that arrive during the raid (1.4): the BTR and the airdrop
// plane. Neither type has Light code of its own: any lights are prefab children, and the BTR spawns mid-raid,
// after the raid-start lamp gather (RtLamps), so they are not in the lamp table. Here every point / spot Light under the vehicle is
// registered with the dynamic-light registry as kind Vehicle (bounce light only, like the lamps). The registry reads each Light
// every frame (enabled state, position, colour, intensity; unculled through its CullingLightObject) and frees it by itself when the
// Light or the owner is destroyed.
//
// Hooks: postfix EFT.Vehicle.BTRView.Start() (owner = the BTRView), postfix EFT.Airdrop.ClientAirPlane.TakeFromPool() (owner = the
// plane's synchronizable object; the plane is pooled) and postfix ClientAirPlane.ReturnToPool() (its lights unregistered).
// Left out per Light (Keep): not a point / spot light, an infrared colour, already in the lamp table (RtLamps.LampIndexOfLight: a
// vehicle that was in the scene at the gather), under a Player (crew members' flashlights are RtSrcTactical's). While the lamp table
// is not complete yet (RtLamps.AreaReady false: the raid start), the vehicle waits in a small queue that Tick takes up.
// One census line per vehicle: "[vehicles] BTR '...': N lights, K registered (left out: ...)". The asset side (which lights the
// prefabs carry) is unknown: the census answers it in the first raid with a BTR or an airdrop.
// Setting "Vehicle and plane lights" (RT: 6. Lamps, default on, live: off unregisters them, on registers the known vehicles again).
using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace ToastRT
{
    internal static class RtSrcVehicles
    {
        internal const byte Ok = 0, SkipType = 1, SkipIr = 2, SkipLamp = 3, SkipPlayer = 4;

        /// <summary>Which lights of a vehicle are registered (pure function, covered by test/Lights14Test.cs).</summary>
        internal static byte Keep(bool spotOrPoint, bool ir, bool inLampTable, bool underPlayer) =>
            !spotOrPoint ? SkipType : ir ? SkipIr : inLampTable ? SkipLamp : underPlayer ? SkipPlayer : Ok;

        private sealed class Veh { public UnityEngine.Object owner; public Transform root; public string what; public int reg; }
        private static readonly List<Veh> _known = new List<Veh>();     // vehicles seen this raid (re-sync on the setting)
        private static readonly List<Veh> _pending = new List<Veh>();   // waiting for the lamp table
        private static readonly List<Light> _tmp = new List<Light>();
        private static bool _ok, _settingHooked;
        internal static int Registered;

        private static bool On => RtLampsConfig.Vehicles == null || RtLampsConfig.Vehicles.Value;

        internal static void Install(Harmony h, Action<string> warn)
        {
            int ok = 0;
            try
            {
                var st = AccessTools.DeclaredMethod(typeof(EFT.Vehicle.BTRView), nameof(EFT.Vehicle.BTRView.Start), Type.EmptyTypes);
                if (st == null) throw new MissingMethodException("BTRView.Start");
                h.Patch(st, postfix: new HarmonyMethod(AccessTools.Method(typeof(RtSrcVehicles), nameof(BtrPostfix))));
                ok++;
            }
            catch (Exception e) { warn?.Invoke("[vehicles] BTR hook not installed (" + e.Message + "): the BTR's lights add no bounce"); }
            try
            {
                var take = AccessTools.DeclaredMethod(typeof(EFT.Airdrop.ClientAirPlane), nameof(EFT.Airdrop.ClientAirPlane.TakeFromPool), Type.EmptyTypes);
                var ret = AccessTools.DeclaredMethod(typeof(EFT.Airdrop.ClientAirPlane), nameof(EFT.Airdrop.ClientAirPlane.ReturnToPool), Type.EmptyTypes);
                if (take == null || ret == null) throw new MissingMethodException("ClientAirPlane.TakeFromPool / ReturnToPool");
                h.Patch(take, postfix: new HarmonyMethod(AccessTools.Method(typeof(RtSrcVehicles), nameof(PlaneTakePostfix))));
                h.Patch(ret, postfix: new HarmonyMethod(AccessTools.Method(typeof(RtSrcVehicles), nameof(PlaneReturnPostfix))));
                ok += 2;
            }
            catch (Exception e) { warn?.Invoke("[vehicles] airdrop plane hooks not installed (" + e.Message + "): the plane's lights add no bounce"); }
            _ok = ok > 0;
            if (!_settingHooked && RtLampsConfig.Vehicles != null)
            {
                _settingHooked = true;
                RtLampsConfig.Vehicles.SettingChanged += (_, __) => { try { Resync(); } catch (Exception e) { RtModule.Log("[vehicles] re-sync failed: " + e.Message); } };
            }
            RtModule.Log("[vehicles] hooks installed: " + ok + " of 3 (BTRView.Start, ClientAirPlane.TakeFromPool / ReturnToPool); \"Vehicle and plane lights\" " + (On ? "on" : "off"));
        }

        private static void BtrPostfix(EFT.Vehicle.BTRView __instance)
        {
            try { if (__instance != null) See(__instance, __instance.transform, "BTR"); }
            catch (Exception e) { Once("BTRView.Start", e); }
        }

        private static void PlaneTakePostfix(EFT.Airdrop.ClientAirPlane __instance)
        {
            try
            {
                Transform t = __instance != null ? __instance.SyncObjectTransform : null;
                if (t != null) See(t.gameObject, t, "airdrop plane");
            }
            catch (Exception e) { Once("ClientAirPlane.TakeFromPool", e); }
        }

        private static void PlaneReturnPostfix(EFT.Airdrop.ClientAirPlane __instance)
        {
            try
            {
                Transform t = __instance != null ? __instance.SyncObjectTransform : null;
                if (t == null) return;
                int n = RtDynamicLights.UnregisterOwner(t.gameObject);
                Registered = Math.Max(0, Registered - n);
                if (n > 0) RtModule.Log("[vehicles] airdrop plane back in the pool: " + n + " light(s) unregistered");
            }
            catch (Exception e) { Once("ClientAirPlane.ReturnToPool", e); }
        }

        private static void See(UnityEngine.Object owner, Transform root, string what)
        {
            if (!_ok || owner == null || root == null) return;
            Veh v = null;
            for (int i = 0; i < _known.Count; i++) if (ReferenceEquals(_known[i].owner, owner)) { v = _known[i]; break; }
            if (v == null)
            {
                for (int i = _known.Count - 1; i >= 0; i--) if (_known[i].owner == null) _known.RemoveAt(i);   // destroyed (last raid)
                v = new Veh { owner = owner, root = root, what = what };
                _known.Add(v);
            }
            if (!RtLamps.AreaReady) { if (!_pending.Contains(v)) _pending.Add(v); return; }   // the lamp table first (dedupe)
            Scan(v, true);
        }

        /// <summary>Registers (setting on) the kept lights of one vehicle; logs the census the first time.</summary>
        private static void Scan(Veh v, bool log)
        {
            if (v.owner == null || v.root == null) return;
            _tmp.Clear();
            v.root.GetComponentsInChildren(true, _tmp);
            int[] skip = new int[5];
            int reg = 0;
            for (int i = 0; i < _tmp.Count; i++)
            {
                Light l = _tmp[i];
                if (l == null) continue;
                LightType t = l.type;
                byte k = Keep(t == LightType.Point || t == LightType.Spot, RtDirect.IsIr(l.color), RtLamps.LampIndexOfLight(l) >= 0,
                              l.GetComponentInParent<EFT.Player>() != null);
                skip[k]++;
                if (k != Ok) continue;
                if (On && RtDynamicLights.Register(l, RtDynKind.Vehicle, v.owner) != 0) reg++;
            }
            Registered += reg - v.reg; v.reg = reg;
            if (log)
                RtModule.Log("[vehicles] " + v.what + " '" + v.root.name + "': " + _tmp.Count + " light(s), " + reg + " registered" + (On ? "" : " (setting off)")
                             + "; left out: " + skip[SkipType] + " not point / spot, " + skip[SkipIr] + " infrared, " + skip[SkipLamp] + " already lamps, "
                             + skip[SkipPlayer] + " under a player; registry " + RtDynamicLights.Registered + " registered");
            _tmp.Clear();
        }

        private static void Resync()
        {
            for (int i = _known.Count - 1; i >= 0; i--)
            {
                Veh v = _known[i];
                if (v.owner == null) { _known.RemoveAt(i); continue; }
                if (!On) { RtDynamicLights.UnregisterOwner(v.owner); v.reg = 0; }
                else if (RtLamps.AreaReady) Scan(v, false);
            }
            if (!On) Registered = 0;
            RtModule.Log("[vehicles] \"Vehicle and plane lights\" " + (On ? "on" : "off") + ": " + Registered + " vehicle light(s) registered");
        }

        /// <summary>RtDynamicLights.Frame: vehicles that waited for the lamp table. One list check on a steady frame.</summary>
        internal static void Tick()
        {
            if (_pending.Count == 0 || !RtLamps.AreaReady) return;
            for (int i = 0; i < _pending.Count; i++) Scan(_pending[i], true);
            _pending.Clear();
        }

        /// <summary>Raid end (RtDynamicLights.Clear already dropped every registration): the counts start again.</summary>
        internal static void EndRaid()
        {
            Registered = 0;
            for (int i = _known.Count - 1; i >= 0; i--) { _known[i].reg = 0; if (_known[i].owner == null) _known.RemoveAt(i); }
            _pending.Clear();
        }

        private static bool _errLogged;
        private static void Once(string where, Exception e)
        {
            if (_errLogged) return;
            _errLogged = true;
            RtModule.Log("[vehicles] error in the " + where + " postfix (logged once, the game is not affected): " + e);
        }
    }
}
