// RtSrcExplosions.cs - explosions as short-lived synthetic dynamic lights (RtDynamicLights, kind Explosion). Covers grenades, mines,
// launcher / SPG rounds, artillery shells, flashbangs and bursting lamps. Bounce light only, like the lamps; the game draws its own
// direct light and particles.
//
// Two Harmony postfixes:
//   - Effects.EmitGrenade(string ename, Vector3 position, Vector3 normal, float volume): the single entry point of every explosion
//     (Grenade.Explosion, launcher hits, mines, minefields, artillery, flashbang). The 12 newer "mediator" effects have
//     Effect.Light off: their flash is a light from the particle system's Lights module, which C# cannot see, so it is spawned
//     from the table below (values read from effects.bundle): a main flash plus an area flash, each peak scaled by the particle
//     alpha (linear 0 -> 1 by 4.6 % of the particle's life, back to 0 by 26.7 %). Effects with Light on are skipped here: the game
//     puts them into its LightPool, which the second postfix mirrors. A name the game does not know spawns nothing (the game shows
//     nothing either). A name with a particle mediator that is not in the table is logged once and gets a conservative default
//     flash (Default).
//   - LightPool.Add(Vector3 position, Color color, float range, float intensity, float time, bool shadows): the older pool-based
//     effects with the game's own parameters (Flashbang 35 m / 12 / 1 s, Grenade / Grenade_indoor 30 m / 8 / 0.1 s, destroyed lamps
//     "Lamp" 12 m / 8 / 0.5 s and "Gaslamp" 10 m / 6 / 0.5 s; these come through Effects.Emit(string), not EmitGrenade). Uses the
//     same linear intensity fade as LightPool.LightStruct.Update (the game also shrinks the range; we keep it). Bullet impact sparks
//     (range < 2 m and intensity <= 5: Concrete, Metal, Sparks, Helmet...) are skipped.
//   This mirrors the game's pooled lights without walking the pool every frame: it takes the exact Add parameters and has no
//   pooled Light to track.
// Light shadows (RtDirect): the LightPool.Add postfix also keeps the real pool Light (LightPool._used.Last after Add) with its end
// time, whatever "Explosions in bounce" says (only while ray-traced light shadows want it); RtDirect reads it live every frame.
// The EmitGrenade postfix likewise hands the effect's particle mediator to RtSrcParticleLights, which rebuilds the Lights-module
// lights from the live particles for their shadows (the table below stays the source of their bounce light).
// Lights spawn only while RT draws (RtFrame.Drawing) and "Dynamic lights" + "Explosions in bounce" are on; otherwise a light spawned
// while RT is paused would start its fade only when RT resumes.
// 1.4:
//   - Effect.Emit: the flashes of the table are spawned from a postfix on Systems.Effects.Effects+Effect.Emit, which runs after
//     the game's 10-emits-per-frame cap (Effects.Update drops the rest of a frame's queue) and its visibility / point-of-view gate:
//     we light exactly what the game shows. Only emits with isGrenade (the EmitGrenade path) or a table name are considered; bullet
//     impacts return after two field reads. When this postfix is installed the EmitGrenade postfix spawns nothing (it still hands
//     the particle mediator to RtSrcParticleLights); without it the EmitGrenade path is the fallback.
//   - Rockets: rocket launcher hits (RocketProjectile.Explosion -> ExplosionModel.Explode) go through no Effects call, no
//     LightPool and no Light: the game gives them no light at all. A postfix on ExplosionModel.Explode(Vector3) (an
//     iterator: the postfix runs once, when RocketProjectile.Explosion creates the coroutine) spawns the spg_explosion pair of the
//     table at the epicentre, the main flash's range scaled by the rocket's ExplosionRadius (clamped 8..15 m). Setting "Rocket
//     explosions" (RT: 6. Lamps, default on, live).
// Debug: "RT: 5. Debug > Test: explosion effect" takes an effect name and calls the game's own EmitGrenade 5 m in front of the
// camera (real particles, sound and this postfix), then resets itself to "".
using System;
using System.Collections.Generic;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace ToastRT
{
    internal static class RtSrcExplosions
    {
        internal struct Flash { public float range, intensity, life; public Color color; }
        internal struct Row { public string name; public Flash main, area; public bool hasArea; }

        // colours of the particle Lights modules (gamma space, from effects.bundle)
        private static readonly Color Hot = new Color(1f, 0.594f, 0.354f), Area = new Color(0.981f, 0.517f, 0.227f),
                                      Pale = new Color(1f, 0.863f, 0.646f), NewG = new Color(1f, 0.821f, 0.533f), Shell = new Color(1f, 0.82f, 0.542f);
        internal const float Rise = 0.046f, Fall = 0.267f;   // particle alpha: peak at 4.6 % of the life, 0 at 26.7 %
        internal const float Lift = 0.5f;                    // m along the normal: the fireball is above the ground, not in it

        /// <summary>Flash values of the 12 newer effects (Effect.Light off, light from the particle Lights module), read from the game's
        /// effect prefabs: range m, intensity, life s. big_round_impact has no Lights module at all (range 0 = no light).</summary>
        internal static readonly Row[] Table =
        {
            R("Grenade_new",                 7f,    7.5f, 0.5f, NewG,  6.17f, 2f, 1.0f),
            R("Grenade_new2",                6.17f, 3f,   0.5f, Pale),
            R("smallgrenade_expl",           6.17f, 3f,   0.5f, Pale),
            R("Gas_explosion",               6.17f, 3f,   0.5f, Pale),
            R("Fire_extinguished",           6.17f, 3f,   0.5f, Pale),
            R("big_explosion",               10f,   10f,  0.5f, Hot,   8f, 4f, 1.7f),
            R("landmine",                    10f,   10f,  0.5f, Hot,   8f, 4f, 1.7f),
            R("Artillery_mine",              10f,   10f,  0.5f, Hot,   8f, 4f, 1.7f),   // 7 sub-explosions: one centre pair is enough
            R("spg_explosion",               11f,   12f,  0.5f, Hot,   8f, 6f, 1.7f),
            R("big_smoky_explosion",         11f,   12f,  0.2f, Hot,   8f, 6f, 1.7f),
            R("big_round_impact_explosive",  3f,    2f,   0.5f, Shell),
            R("big_round_impact",            0f,    0f,   0f,   Shell),                  // no Lights module in its prefab
        };
        /// <summary>Unknown mediator effect (not in the table): a small grenade's flash.</summary>
        internal static readonly Flash Default = new Flash { range = 6f, intensity = 3f, life = 0.5f, color = new Color(1f, 0.75f, 0.5f) };

        private static Row R(string n, float r, float i, float l, Color c, float ar = 0f, float ai = 0f, float al = 0f, Color? ac = null) =>
            new Row { name = n, main = new Flash { range = r, intensity = i, life = l, color = c },
                      area = new Flash { range = ar, intensity = ai, life = al, color = ac ?? Area }, hasArea = ar > 0f };

        internal static int Find(string name)
        {
            if (name == null) return -1;
            for (int i = 0; i < Table.Length; i++) if (string.Equals(Table[i].name, name, StringComparison.Ordinal)) return i;
            return -1;
        }

        // ============================================================================================ config
        internal static ConfigEntry<bool> Enabled;
        internal static ConfigEntry<string> TestEffect;

        internal static void Bind(ConfigFile c)
        {
            Enabled = c.Bind(RtLampsConfig.S6, "Explosions in bounce", true, new ConfigDescription(
                "Grenades, mines, flashbangs, artillery and bursting lamps light up their surroundings for a moment. Needs \"Dynamic lights\".",
                null, new Redstone.ConfigurationManagerAttributes { Order = 550 }));
            var names = new List<string> { "" };
            foreach (Row r in Table) names.Add(r.name);
            names.Add("Flashbang"); names.Add("Grenade");
            TestEffect = c.Bind(RtConfig.S5, "Test: explosion effect", "", new ConfigDescription(
                "For testing: plays this explosion effect 5 m in front of you (no damage), then resets itself.",
                new AcceptableValueList<string>(names.ToArray()), new Redstone.ConfigurationManagerAttributes { Order = 290 }));
        }

        // ============================================================================================ pure core (covered by offline tests)
        internal static int Spawned, Unknown, Skipped;         // counters for the log and the tests
        private static readonly HashSet<string> _unknownLogged = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>Decides what an EmitGrenade call spawns and spawns it. effectKnown: the game's Effects has the name; effectLight:
        /// its Effect.Light is on (the pool postfix spawns that one); hasMediator: it has a particle mediator. pos is already lifted.
        /// Returns the number of lights spawned; `what` is the log text; firstUnknown is true the first time an unknown name is seen.</summary>
        internal static int OnGrenade(string name, Vector3 pos, bool effectKnown, bool effectLight, bool hasMediator, out string what, out bool firstUnknown)
        {
            firstUnknown = false;
            if (!effectKnown) { what = "not an effect of the game: no light"; Skipped++; return 0; }
            if (effectLight) { what = "pool light (LightPool.Add postfix)"; return 0; }
            int i = Find(name);
            if (i >= 0)
            {
                Row r = Table[i];
                if (!(r.main.range > 0f)) { what = "no light in the game's effect"; Skipped++; return 0; }
                int n = SpawnFlash(pos, r.main);
                if (r.hasArea) n += SpawnFlash(pos, r.area);
                what = "main " + F(r.main) + (r.hasArea ? " + area " + F(r.area) : "");
                Spawned += n;
                return n;
            }
            if (!hasMediator) { what = "no light in the game's effect"; Skipped++; return 0; }
            firstUnknown = _unknownLogged.Add(name ?? "");
            Unknown++;
            int k = SpawnFlash(pos, Default);
            Spawned += k;
            what = "UNKNOWN effect name: default " + F(Default);
            return k;
        }

        /// <summary>Mirrors LightPool.Add: the game's parameters, linear fade over `time`. Impact sparks (range &lt; 2 m and
        /// intensity &lt;= 5) are skipped. Returns the number of lights spawned (0 / 1).</summary>
        internal static int OnPoolLight(Vector3 pos, Color color, float range, float intensity, float time)
        {
            if (range < 2f && intensity <= 5f) { return 0; }                 // bullet impact sparks: not worth a light slot
            if (!(time > 0f) || !(intensity > 0f) || !(range > 0f)) return 0;
            int h = RtDynamicLights.SpawnShaped(RtDynKind.Explosion, pos, color, intensity, range, time, 0f, 1f);   // rise 0, fall 1: linear 1 -> 0
            if (h != 0) Spawned++;
            return h != 0 ? 1 : 0;
        }

        private static int SpawnFlash(Vector3 pos, Flash f) =>
            f.range > 0f && f.intensity > 0f && f.life > 0f && RtDynamicLights.SpawnShaped(RtDynKind.Explosion, pos, f.color, f.intensity, f.range, f.life, Rise, Fall) != 0 ? 1 : 0;

        private static string F(Flash f) => f.range.ToString("0.##") + " m / " + f.intensity.ToString("0.##") + " / " + f.life.ToString("0.0#") + " s";

        // ============================================================================================ hooks (game)
        private static AccessTools.FieldRef<Systems.Effects.Effects, Dictionary<string, Systems.Effects.Effects.Effect>> _names;
        private static bool _errLogged, _hooked, _testHooked;

        internal static void Install(Harmony h, Action<string> warn)
        {
            try
            {
                var eg = AccessTools.DeclaredMethod(typeof(Systems.Effects.Effects), nameof(Systems.Effects.Effects.EmitGrenade), new[] { typeof(string), typeof(Vector3), typeof(Vector3), typeof(float) });
                var la = AccessTools.DeclaredMethod(typeof(Systems.Effects.LightPool), nameof(Systems.Effects.LightPool.Add), new[] { typeof(Vector3), typeof(Color), typeof(float), typeof(float), typeof(float), typeof(bool) });
                if (eg == null || la == null) throw new MissingMethodException((eg == null ? "Effects.EmitGrenade " : "") + (la == null ? "LightPool.Add" : ""));
                _names = AccessTools.FieldRefAccess<Systems.Effects.Effects, Dictionary<string, Systems.Effects.Effects.Effect>>("_names");
                h.Patch(eg, postfix: new HarmonyMethod(AccessTools.Method(typeof(RtSrcExplosions), nameof(GrenadePostfix))));
                h.Patch(la, postfix: new HarmonyMethod(AccessTools.Method(typeof(RtSrcExplosions), nameof(PoolPostfix))));
                _hooked = true;
                RtModule.Log("[explosions] postfixes on Effects.EmitGrenade + LightPool.Add installed (" + Table.Length + " table effects; impact sparks skipped)");
            }
            catch (Exception e) { warn?.Invoke("[explosions] postfixes not installed (" + e.Message + "): explosions add no bounce light"); }
            if (!_testHooked && TestEffect != null) { _testHooked = true; TestEffect.SettingChanged += (_, __) => TestEmit(); }
            Install14(h, warn);
        }

        // ============================================================================================ 1.4: Effect.Emit, rockets
        internal static bool EmitHooked;      // the Effect.Emit postfix spawns the table flashes (the EmitGrenade postfix does not)
        internal static int Rockets;          // rocket flashes spawned (log / tests)
        internal static readonly Row Rocket = Table[Find("spg_explosion")];

        /// <summary>The flash pair of a rocket hit: the spg_explosion row, the main range = clamp(ExplosionRadius, 8, 15) m (a radius
        /// of 0 or less keeps the row's 11 m). Returns the number of lights spawned.</summary>
        internal static int OnRocket(Vector3 epicenter, float explosionRadius)
        {
            Flash main = Rocket.main;
            if (explosionRadius > 0f) main.range = Mathf.Clamp(explosionRadius, 8f, 15f);
            int n = SpawnFlash(epicenter, main) + (Rocket.hasArea ? SpawnFlash(epicenter, Rocket.area) : 0);
            Spawned += n; Rockets += n > 0 ? 1 : 0;
            return n;
        }

        /// <summary>Does an Effect.Emit call spawn a table flash? Only emits the game shows (visible hit point, third-person point of
        /// view), only effects without a pool light (those come through LightPool.Add), only the EmitGrenade path or a table name.</summary>
        internal static bool EmitWanted(bool light, bool hasMediator, bool isGrenade, bool visible, bool thirdPerson, string name) =>
            !light && visible && thirdPerson && (isGrenade ? true : hasMediator && Find(name) >= 0);

        private static void Install14(Harmony h, Action<string> warn)
        {
            try
            {
                var em = AccessTools.DeclaredMethod(typeof(Systems.Effects.Effects.Effect), nameof(Systems.Effects.Effects.Effect.Emit),
                    new[] { typeof(Vector3), typeof(Vector3), typeof(EFT.Ballistics.BallisticCollider), typeof(bool), typeof(float), typeof(bool), typeof(bool), typeof(bool), typeof(EFT.EPointOfView) });
                if (em == null) throw new MissingMethodException("Effects.Effect.Emit");
                h.Patch(em, postfix: new HarmonyMethod(AccessTools.Method(typeof(RtSrcExplosions), nameof(EmitPostfix))));
                EmitHooked = true;
                RtModule.Log("[explosions] postfix on Effects.Effect.Emit installed: explosion flashes follow the game's 10-per-frame cap and visibility (EmitGrenade spawns no light now)");
            }
            catch (Exception e) { warn?.Invoke("[explosions] Effect.Emit postfix not installed (" + e.Message + "): EmitGrenade stays the source of the flashes"); }
            try
            {
                var ex = AccessTools.DeclaredMethod(typeof(EFT.RocketLauncher.Explosion.ExplosionModel), nameof(EFT.RocketLauncher.Explosion.ExplosionModel.Explode), new[] { typeof(Vector3) });
                if (ex == null) throw new MissingMethodException("ExplosionModel.Explode(Vector3)");
                h.Patch(ex, postfix: new HarmonyMethod(AccessTools.Method(typeof(RtSrcExplosions), nameof(RocketPostfix))));
                RtModule.Log("[explosions] postfix on ExplosionModel.Explode installed (rocket hits light up); \"Rocket explosions\" " + (RtFrame.B(RtLampsConfig.Rockets, true) ? "on" : "off"));
            }
            catch (Exception e) { warn?.Invoke("[explosions] rocket postfix not installed (" + e.Message + "): rocket hits add no light"); }
            // the other 1.4 sources install here too (RtModule calls this file's Install; no other hot file is touched)
            RtSrcTracers.Install(h, warn);
            RtSrcVehicles.Install(h, warn);
            RtSrcFires.Install(h, warn);
        }

        private static void EmitPostfix(Systems.Effects.Effects.Effect __instance, Vector3 position, Vector3 normal, bool isHitPointVisible, bool isGrenade, EFT.EPointOfView pov)
        {
            try
            {
                if (__instance == null || __instance.Light) return;                             // bullet impacts and pool effects: two field reads
                bool med = __instance.BasicParticleSystemMediator != null;
                if (!EmitWanted(false, med, isGrenade, isHitPointVisible, pov == EFT.EPointOfView.ThirdPerson, __instance.Name)) return;
                if (!Live()) return;
                Vector3 n = normal.sqrMagnitude > 1e-6f ? normal.normalized : Vector3.up;
                Vector3 p = position + n * Lift;
                int k = OnGrenade(__instance.Name, p, true, false, med, out string what, out bool first);
                if (k == 0) { Log("[explosions] " + __instance.Name + " (emit): " + what); return; }
                if (Find(__instance.Name) < 0 && !first) return;
                Log("[explosions] " + __instance.Name + " (emit) at " + p.ToString("F1") + Dist(p) + ": " + k + " light(s), " + what);
            }
            catch (Exception x) { Err("Effect.Emit", x); }
        }

        private static void RocketPostfix(EFT.RocketLauncher.Explosion.ExplosionModel __instance, Vector3 epicenter)
        {
            try
            {
                if (!Live() || !RtFrame.B(RtLampsConfig.Rockets, true)) return;
                float radius = 0f;
                try { var ps = __instance != null && __instance._explosionSettings != null ? __instance._explosionSettings.PhysicalSettings : null; if (ps != null) radius = ps.ExplosionRadius; }
                catch (Exception) { }
                Vector3 p = epicenter + Vector3.up * Lift;
                int k = OnRocket(p, radius);
                Log("[explosions] rocket at " + p.ToString("F1") + Dist(p) + ": " + k + " light(s), radius " + radius.ToString("0.#") + " m (spg_explosion pair)");
            }
            catch (Exception x) { Err("ExplosionModel.Explode", x); }
        }

        private static bool Live() => RtModule.Up && RtModule.AbActive && RtFrame.Drawing
                                      && RtFrame.B(RtDynamicLights.Enabled, true) && RtFrame.B(Enabled, true);

        private static void GrenadePostfix(Systems.Effects.Effects __instance, string ename, Vector3 position, Vector3 normal)
        {
            try
            {
                bool shadows = RtDirect.WantsParticles, live = Live();
                if (!live && !shadows) return;
                Dictionary<string, Systems.Effects.Effects.Effect> names = _names != null ? _names(__instance) : null;
                Systems.Effects.Effects.Effect e = null;
                bool known = ename != null && names != null && names.TryGetValue(ename, out e) && e != null;
                bool med = known && e.BasicParticleSystemMediator != null;
                if (shadows && med) RtSrcParticleLights.Watch(e.BasicParticleSystemMediator, Time.time);   // light shadows: whatever "Explosions in bounce" says
                if (!live || EmitHooked) return;                                                            // 1.4: Effect.Emit spawns the flash
                Vector3 n = normal.sqrMagnitude > 1e-6f ? normal.normalized : Vector3.up;
                Vector3 p = position + n * Lift;
                int k = OnGrenade(ename, p, known, known && e.Light, med, out string what, out bool first);
                if (k == 0) { if (!(known && e.Light)) Log("[explosions] " + ename + ": " + what); return; }   // pool lights: the pool postfix logs
                if (Find(ename) < 0 && !first) return;                                                           // an unknown name: logged once
                Log("[explosions] " + ename + " at " + p.ToString("F1") + Dist(p) + ": " + k + " light(s), " + what);
            }
            catch (Exception x) { Err("EmitGrenade", x); }
        }

        // ---- light shadows (RtDirect): the pool's live Lights and their end times
        internal static readonly PoolTracker<Light> DirectPool = new PoolTracker<Light>(16);

        /// <summary>A pool light worth a light shadow: not a bullet impact spark, and a real light.</summary>
        internal static bool PoolShadowWorth(float range, float intensity, float time) =>
            !(range < 2f && intensity <= 5f) && time > 0f && intensity > 0f && range > 0f;

        private static void CapturePool(Systems.Effects.LightPool pool, float range, float intensity, float time)
        {
            if (!RtDirect.WantsSources || pool == null || !PoolShadowWorth(range, intensity, time)) return;
            LinkedListNode<Systems.Effects.LightPool.LightStruct> last = pool._used != null ? pool._used.Last : null;
            Light l = last != null && last.Value != null ? last.Value.LightScript : null;   // the struct Add just started
            if (l != null) DirectPool.Add(l, Time.time + time);
        }

        private static void PoolPostfix(Systems.Effects.LightPool __instance, Vector3 position, Color color, float range, float intensity, float time)
        {
            try
            {
                CapturePool(__instance, range, intensity, time);
                if (!Live() || (range < 2f && intensity <= 5f)) return;
                if (OnPoolLight(position, color, range, intensity, time) > 0)
                    Log("[explosions] pool light at " + position.ToString("F1") + Dist(position) + ": " + range.ToString("0.#") + " m / " + intensity.ToString("0.#")
                        + " / " + time.ToString("0.0#") + " s, linear fade (game's LightPool values)");
            }
            catch (Exception x) { Err("LightPool.Add", x); }
        }

        private static string Dist(Vector3 p)
        {
            Camera c = RtFrame.Cam;
            return c != null ? ", " + Vector3.Distance(c.transform.position, p).ToString("0.0") + " m from the camera" : "";
        }

        private static void Log(string s) { if (_logN < 400) { _logN++; RtModule.Log(s); } }   // rare events; capped per session
        private static int _logN;

        private static void Err(string where, Exception x)
        {
            if (_errLogged) return;
            _errLogged = true;
            RtModule.Log("[explosions] error in the " + where + " postfix (ignored, logged once): " + x);
        }

        /// <summary>Debug setting: calls the game's own EmitGrenade with the chosen name 5 m ahead, near the floor below the camera,
        /// then resets the setting.</summary>
        private static void TestEmit()
        {
            try
            {
                string name = TestEffect.Value;
                if (string.IsNullOrEmpty(name)) return;
                TestEffect.Value = "";
                var fx = Comfort.Common.Singleton<Systems.Effects.Effects>.Instance;
                Camera cam = RtFrame.Cam;
                if (fx == null || cam == null) { RtModule.Log("[explosions] test " + name + ": no " + (fx == null ? "Effects" : "camera")); return; }
                Vector3 f = cam.transform.forward; f.y = 0f;
                f = f.sqrMagnitude > 1e-4f ? f.normalized : Vector3.forward;
                Vector3 p = cam.transform.position + f * 5f + Vector3.down * 1.5f;
                RtModule.Log("[explosions] test: EmitGrenade(" + name + ") at " + p.ToString("F1") + " (hooks " + (_hooked ? "on" : "off") + ", live " + Live() + ")");
                fx.EmitGrenade(name, p, Vector3.up, 0.3f);
            }
            catch (Exception x) { RtModule.Log("[explosions] test emit failed: " + x.Message); }
        }
    }

    /// <summary>Short-lived lights by reference with an end time (light shadows of the game's LightPool lights). The pool reuses its
    /// Lights: adding a Light that is already here only moves its end time. Full: the entry that ends first is replaced. Generic so
    /// the offline tests can drive it with fake lights. No allocation after construction.</summary>
    internal sealed class PoolTracker<TL> where TL : class
    {
        private readonly TL[] _l;
        private readonly float[] _until;
        private int _n;

        internal PoolTracker(int capacity) { _l = new TL[capacity]; _until = new float[capacity]; }

        internal int Count => _n;
        internal TL Light(int i) => _l[i];
        internal float Until(int i) => _until[i];

        internal void Add(TL light, float until)
        {
            if (light == null) return;
            for (int i = 0; i < _n; i++) if (ReferenceEquals(_l[i], light)) { _until[i] = until; return; }
            int k = _n;
            if (_n < _l.Length) _n++;
            else { k = 0; for (int i = 1; i < _n; i++) if (_until[i] < _until[k]) k = i; }
            _l[k] = light; _until[k] = until;
        }

        /// <summary>Drops the entries past their end time or whose light is gone. Returns how many are left.</summary>
        internal int Expire(float now, Func<TL, bool> dead)
        {
            int o = 0;
            for (int i = 0; i < _n; i++)
            {
                if (now > _until[i] || dead(_l[i])) continue;
                _l[o] = _l[i]; _until[o] = _until[i]; o++;
            }
            for (int i = o; i < _n; i++) _l[i] = null;
            _n = o;
            return _n;
        }

        internal void Clear() { for (int i = 0; i < _n; i++) _l[i] = null; _n = 0; }
    }
}
