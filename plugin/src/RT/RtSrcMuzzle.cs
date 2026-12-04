// RtSrcMuzzle.cs - muzzle flashes of every shooter as dynamic lights of kind MuzzleFlash (bounce light only; the game draws the
// direct light). This covers the local player, other players and bots, because Fika simulates every shot locally:
// ObservedFirearmController -> FirearmController.InitiateShot -> Firearms.PlayShotEffects -> MuzzleManager.Shot.
//
// Hook: postfix MuzzleManager.Shot(bool isVisible, float sqrCameraDistance). On the first shot of a weapon (or after the raid-end
// Clear, or when the weapon changes hands) the game's own muzzle Light is registered once with RtDynamicLights, with the
// MuzzleManager as owner so it is freed when the weapon is destroyed. That Light is MuzzleManager.Light (a MuzzleLight) and its
// Lights[]: a point light created in code 0.05 m behind the fireport, colour (1, 0.65, 0.45), intensity 2 x curve, range 6-12 m
// random per shot, on for 0.06 s. No weapon asset brings its own light.
// From then on the registry reads that Light every frame (position at the muzzle, the game's intensity / range / colour), and its
// hold-and-decay envelope ("Muzzle flash hold (s)", default 0.08) turns the 4-frame pulses of automatic fire into a steady
// flicker; the denoiser hint marks only a burst's start and end. Weapons whose muzzle jets have chance 0 get no game light
// (MuzzleManager.LateUpdateLights), so their registration never turns on.
// The local player's own weapon (Player.IsYourPlayer above the MuzzleManager) is pinned: the dynamic top-N never evicts it.
// Cost: per shot one dictionary lookup + IsValid (no allocation); nothing per frame here (the registry reads the Light).
// Light shadows (RtDirect): the same postfix also keeps the last shots' MuzzleLights in a small table with their owner flag, whatever
// "Muzzle flashes in bounce" says (only while ray-traced light shadows want them). RtDirect reads those Lights live every frame.
// 1.4: the game lights a shot only if the weapon has muzzle jets and the shooter is visible or within 20 m
// (MuzzleManager.Shot: _summaryJetsProbability > 0 && (isVisible || sqrCameraDistance < 400)). An off-screen shooter further away
// therefore lights nothing; for those shots a timed light of our own is spawned at the muzzle with the game's MuzzleLight values:
// colour (1, 0.65, 0.45), intensity 2, range 6-12 m (random per shot, as MuzzleLight rolls it), 0.05 s (then the kind's hold-and-
// decay envelope). Setting "Distant shooter flashes" (RT: 6. Lamps, default on, needs "Muzzle flashes in bounce").
// Log: "[muzzle] own weapon ... registered (pinned)" once per weapon, and a line every 10 s while shots happen:
// "[muzzle] 10 s: N shots (own N) from N weapons, N muzzle lights registered (N new)". Per-frame on / selected / hint counts are
// in the "dynamic:" part of the [lamps] stats line.
using System;
using System.Collections.Generic;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace ToastRT
{
    internal static class RtSrcMuzzle
    {
        internal static ConfigEntry<bool> Enabled;

        internal static void Bind(ConfigFile c)
        {
            Enabled = c.Bind(RtLampsConfig.S6, "Muzzle flashes in bounce", true, new ConfigDescription(
                "Muzzle flashes (yours, other players' and bots') light up their surroundings. Needs \"Dynamic lights\".",
                null, new Redstone.ConfigurationManagerAttributes { Order = 549 }));
        }

        // ============================================================================================ pure core (covered by offline tests)
        internal struct Entry { public int handle; public object root; public bool own; }
        private static readonly Dictionary<int, Entry> _cache = new Dictionary<int, Entry>(64);
        private const int CacheMax = 1024;
        internal static int Shots, ShotsOwn, Registrations;   // since the last stats line
        private static readonly HashSet<int> _shooters = new HashSet<int>();

        /// <summary>One shot of weapon `id` (instance id), whose hierarchy root is `root`. register(own) registers its light(s) and
        /// returns the first handle (0 = nothing to register yet). Re-registers when the cached handle died (raid end Clear, Light
        /// destroyed) or the root changed (the weapon changed hands). Returns the handle; fresh = registered now.</summary>
        internal static int Track(int id, object root, Func<bool> isOwn, Func<bool, int> register, out bool fresh, out bool own)
        {
            fresh = false;
            Entry e;
            if (_cache.TryGetValue(id, out e) && RtDynamicLights.IsValid(e.handle) && ReferenceEquals(e.root, root))
            {
                own = e.own;
            }
            else
            {
                own = isOwn();
                int h = register(own);
                if (h == 0) { Count(id, own); return 0; }
                if (_cache.Count >= CacheMax) _cache.Clear();
                e = new Entry { handle = h, root = root, own = own };
                _cache[id] = e;
                fresh = true; Registrations++;
            }
            Count(id, own);
            return e.handle;
        }

        private static void Count(int id, bool own) { Shots++; if (own) ShotsOwn++; _shooters.Add(id); }

        internal static int Cached => _cache.Count;

        /// <summary>"Muzzle flashes in bounce" turned off: removes every registered muzzle light from the registry.</summary>
        internal static int DropAll()
        {
            int n = 0;
            foreach (KeyValuePair<int, Entry> kv in _cache) if (RtDynamicLights.Unregister(kv.Value.handle)) n++;
            _cache.Clear();
            return n;
        }

        /// <summary>The stats text for the last window (resets the counters); null when no shot happened.</summary>
        internal static string StatsText(float seconds)
        {
            if (Shots == 0) return null;
            string s = "[muzzle] " + seconds.ToString("0") + " s: " + Shots + " shots (own " + ShotsOwn + ") from " + _shooters.Count + " weapon(s), "
                       + _cache.Count + " muzzle lights registered (" + Registrations + " new); registry " + RtDynamicLights.Registered + " registered, "
                       + RtDynamicLights.OnCount + " on now" + (DistantFlashes > _distLogged ? "; " + (DistantFlashes - _distLogged) + " distant flash(es) of our own" : "");
            _distLogged = DistantFlashes;
            Shots = 0; ShotsOwn = 0; Registrations = 0; _shooters.Clear();
            return s;
        }

        // ============================================================================================ light shadows (RtDirect)
        // The MuzzleLights of the weapons that shot last, with their owner flag. Per shot: a linear search over FlashMax slots, no
        // allocation. RtDirect reads the Lights every frame while a slot's last shot is recent (Time.time, as the game's flash).
        internal const int FlashMax = 32;
        internal static readonly MuzzleLight[] FlashLight = new MuzzleLight[FlashMax];
        internal static readonly bool[] FlashOwn = new bool[FlashMax];
        internal static readonly float[] FlashAt = new float[FlashMax];
        private static readonly int[] _flashId = new int[FlashMax];
        private static readonly object[] _flashRoot = new object[FlashMax];
        internal static int FlashN;

        /// <summary>The slot of weapon `id` (instance id) whose hierarchy root is `root`, stamped with `now`. A new weapon takes a free
        /// slot or the one that shot longest ago. fresh = a new slot or the weapon changed hands (its owner must be checked again).</summary>
        internal static int FlashSlot(int id, object root, float now, int[] ids, object[] roots, float[] at, ref int n, out bool fresh)
        {
            fresh = false;
            for (int i = 0; i < n; i++)
            {
                if (ids[i] != id) continue;
                if (!ReferenceEquals(roots[i], root)) { roots[i] = root; fresh = true; }
                at[i] = now;
                return i;
            }
            int k;
            if (n < ids.Length) k = n++;
            else { k = 0; for (int i = 1; i < n; i++) if (at[i] < at[k]) k = i; }
            ids[k] = id; roots[k] = root; at[k] = now; fresh = true;
            return k;
        }

        private static void DirectShot(MuzzleManager m)
        {
            if (!RtDirect.WantsSources) return;
            MuzzleLight ml = m.Light;
            if (ml == null) return;
            bool fresh;
            int k = FlashSlot(m.GetInstanceID(), m.transform.root, Time.time, _flashId, _flashRoot, FlashAt, ref FlashN, out fresh);
            if (fresh || !ReferenceEquals(FlashLight[k], ml)) { _cur = m; FlashOwn[k] = IsOwnCur(); _cur = null; }
            FlashLight[k] = ml;
        }

        // ============================================================================================ hook (game)
        private static bool _errLogged, _hookedSetting;
        private static float _nextStats;
        private static int _ownLogged;

        internal static void Install(Harmony h, Action<string> warn)
        {
            try
            {
                var shot = AccessTools.DeclaredMethod(typeof(MuzzleManager), nameof(MuzzleManager.Shot), new[] { typeof(bool), typeof(float) });
                if (shot == null) throw new MissingMethodException("MuzzleManager.Shot(bool, float)");
                h.Patch(shot, postfix: new HarmonyMethod(AccessTools.Method(typeof(RtSrcMuzzle), nameof(ShotPostfix))));
                RtModule.Log("[muzzle] postfix on MuzzleManager.Shot installed (hold " + RtFrame.F(RtDynamicLights.MuzzleHold, 0.08f).ToString("0.###") + " s)");
            }
            catch (Exception e) { warn?.Invoke("[muzzle] postfix not installed (" + e.Message + "): muzzle flashes add no bounce light"); }
            if (!_hookedSetting && Enabled != null)
            {
                _hookedSetting = true;
                Enabled.SettingChanged += (_, __) => { try { if (!Enabled.Value) RtModule.Log("[muzzle] off: " + DropAll() + " muzzle lights unregistered"); } catch (Exception) { } };
            }
        }

        private static bool Live() => RtModule.Up && RtModule.AbActive && RtFrame.Drawing
                                      && RtFrame.B(RtDynamicLights.Enabled, true) && RtFrame.B(Enabled, true);

        private static MuzzleManager _cur;
        private static readonly Func<bool> _isOwn = IsOwnCur;
        private static readonly Func<bool, int> _register = RegisterCur;

        private static void ShotPostfix(MuzzleManager __instance, bool isVisible, float sqrCameraDistance)
        {
            try
            {
                if (__instance == null) return;
                DirectShot(__instance);   // light shadows: independent of "Muzzle flashes in bounce"
                if (!Live()) return;
                if (DistantWanted(isVisible, sqrCameraDistance, Jets(__instance), RtFrame.B(RtLampsConfig.DistantFlashes, true))) DistantFlash(__instance);
                MuzzleLight ml = __instance.Light;
                if (ml == null) return;
                _cur = __instance;
                Track(__instance.GetInstanceID(), __instance.transform.root, _isOwn, _register, out bool fresh, out bool own);
                _cur = null;
                if (fresh && own && _ownLogged < 8)
                {
                    _ownLogged++;
                    RtModule.Log("[muzzle] own weapon '" + __instance.transform.root.name + "/" + __instance.name + "' registered (pinned), light at "
                                 + ml.transform.position.ToString("F2"));
                }
                float now = Time.unscaledTime;
                if (_nextStats == 0f) _nextStats = now + 10f;
                else if (now >= _nextStats)
                {
                    string s = StatsText(10f + (now - _nextStats));
                    _nextStats = now + 10f;
                    if (s != null) RtModule.Log(s);
                }
            }
            catch (Exception x)
            {
                _cur = null;
                if (!_errLogged) { _errLogged = true; RtModule.Log("[muzzle] error in the Shot postfix (ignored, logged once): " + x); }
            }
        }

        // ============================================================================================ 1.4: distant shooters
        internal static readonly Color FlashColor = new Color(1f, 0.65f, 0.45f);
        internal const float FlashIntensity = 2f, FlashMinRange = 6f, FlashMaxRange = 12f, FlashSeconds = 0.05f, GameLightSqrDist = 400f;
        internal static int DistantFlashes;   // since the start (log / tests)
        private static int _distLogged;
        private static AccessTools.FieldRef<MuzzleManager, float> _jetsRef;
        private static bool _jetsFailed;

        /// <summary>A shot the game gives no muzzle light although it has jets: shooter not visible and 20 m or further away.</summary>
        internal static bool DistantWanted(bool isVisible, float sqrCameraDistance, float jets, bool setting) =>
            setting && jets > 0f && !isVisible && !(sqrCameraDistance < GameLightSqrDist);

        /// <summary>The game's _summaryJetsProbability (1 when the field cannot be read: the shot is treated as having jets).</summary>
        private static float Jets(MuzzleManager m)
        {
            if (!_jetsFailed && _jetsRef == null)
            {
                try { _jetsRef = AccessTools.FieldRefAccess<MuzzleManager, float>("_summaryJetsProbability"); }
                catch (Exception e) { _jetsFailed = true; RtModule.Log("[muzzle] _summaryJetsProbability not found (distant flashes assume jets): " + e.Message); }
            }
            return _jetsRef != null ? _jetsRef(m) : 1f;
        }

        /// <summary>One timed light at the muzzle with the game's MuzzleLight values (range rolled 6-12 m per shot).</summary>
        internal static int SpawnDistant(Vector3 pos, float range01) =>
            RtDynamicLights.Spawn(RtDynKind.MuzzleFlash, pos, FlashColor, FlashIntensity, Mathf.Lerp(FlashMinRange, FlashMaxRange, Mathf.Clamp01(range01)), 0, FlashSeconds);

        private static void DistantFlash(MuzzleManager m)
        {
            MuzzleLight ml = m.Light;
            Vector3 p = ml != null ? ml.transform.position : m.transform.position;
            if (SpawnDistant(p, UnityEngine.Random.value) != 0) DistantFlashes++;
        }

        private static bool IsOwnCur()
        {
            EFT.Player p = _cur != null ? _cur.GetComponentInParent<EFT.Player>() : null;
            return p != null && p.IsYourPlayer;
        }

        private static int RegisterCur(bool own)
        {
            Light[] ls = _cur.Light.Lights;   // filled in MuzzleLight.Start; while empty, try again on the next shot
            if (ls == null || ls.Length == 0) return 0;
            int first = 0;
            for (int i = 0; i < ls.Length; i++)
            {
                if (ls[i] == null) continue;
                int h = RtDynamicLights.Register(ls[i], RtDynKind.MuzzleFlash, _cur, 1f, own);
                if (first == 0) first = h;
            }
            return first;
        }
    }
}
