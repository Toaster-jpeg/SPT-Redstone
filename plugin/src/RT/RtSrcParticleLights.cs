// RtSrcParticleLights.cs - light shadows for explosion flashes that come from a particle system's Lights module (modern grenades,
// mines, artillery, launcher rounds). Unity creates those lights internally per particle; they are not components, so the game
// gives them no shadow and C# cannot find them as Lights. This file rebuilds each one from the particle system that owns it, in
// the same frame the game's light pass draws it, and hands them to RtDirect as synthetic exact-tier candidates (flash tier).
//
// Where the systems come from: Effects.EmitGrenade (postfix in RtSrcExplosions) names an effect; its BasicParticleSystemMediator
// keeps a few instances of the effect's particle-system tree and plays one per explosion (moved to the hit point). The first time
// a mediator is seen, every ParticleSystem under its instances with an enabled Lights module is collected once, with the module's
// constant values (template light, ratio, max lights, curves, flags, simulation space). Each explosion then marks the mediator as
// watched for WatchSeconds; only watched systems are read, and only while they hold particles.
//
// Per particle (Unity's Lights module):
//   colour    = template colour x (particle colour if "use particle colour")
//   intensity = template intensity x intensity curve(age / lifetime) x (particle alpha if "alpha affects intensity")
//   range     = template range x range curve(age / lifetime) x (particle size if "size affects range")
//   position  = the particle position in world space.
// Curves with two values (random between two curves / constants) use their midpoint. The shadow weight is
// w = safety x ratio x min(1, max lights / particles): the expected share of the particle's light Unity actually draws, scaled
// by "Explosion shadow safety" (below 1 = the ray-traced shadow takes out slightly less light than the flash adds, never more).
// Template lights that already cast a game shadow, infrared colours and lights that miss a world layer are left out.
// Reads run in RtDirect.PreCull (the FPS camera's OnPreCull): particle simulation for the frame has finished, so the values are
// the ones the light pass uses this frame. No history: when the particle is gone, so is its row.
// Pure parts (Reconstruct, Weight, TwoValueMid) are covered by test/DirectTest.cs. No allocation per frame after the first
// explosion of an effect.
using System;
using System.Collections.Generic;
using UnityEngine;

namespace ToastRT
{
    internal static class RtSrcParticleLights
    {
        internal const float WatchSeconds = 3f;      // read a mediator's systems this long after its last explosion
        internal const int MaxCand = 16;             // synthetic candidates per frame (the strongest first are kept by RtDirect's admission)
        internal const int MaxParticles = 32;        // particles read per system per frame (a burst has 1-7)
        internal const int MaxWatched = 16;          // mediators watched at once
        internal const float EndBias = 0.5f;         // m: the shadow ray stops this far before the light (it sits at the impact point)
        internal const float EmitterRadius = 0.3f;   // m: fireball size for the shadow edge

        /// <summary>One rebuilt particle light for this frame.</summary>
        internal struct Cand
        {
            public object key; public uint seed;     // stable identity across frames (system + particle random seed)
            public Vector3 pos; public Color color;  // gamma colour (alpha unused)
            public float intensity, range, weight;
        }
        internal static readonly Cand[] Cands = new Cand[MaxCand];
        internal static int Count;

        // ============================================================================================ pure functions (tests)
        /// <summary>Unity's Lights module for one particle. intensityCurve / rangeCurve = the module's curves evaluated at the
        /// particle's normalised age (multipliers included). particleColor in 0..1 (alpha = particle alpha).</summary>
        internal static void Reconstruct(Color templateColor, float templateIntensity, float templateRange, float intensityCurve, float rangeCurve,
                                         bool useParticleColor, bool alphaAffectsIntensity, bool sizeAffectsRange, Color particleColor, float particleSize,
                                         out Color color, out float intensity, out float range)
        {
            color = useParticleColor ? new Color(templateColor.r * particleColor.r, templateColor.g * particleColor.g, templateColor.b * particleColor.b, 1f)
                                     : new Color(templateColor.r, templateColor.g, templateColor.b, 1f);
            intensity = Mathf.Max(templateIntensity * intensityCurve * (alphaAffectsIntensity ? Mathf.Clamp01(particleColor.a) : 1f), 0f);
            range = Mathf.Max(templateRange * rangeCurve * (sizeAffectsRange ? Mathf.Max(particleSize, 0f) : 1f), 0f);
        }

        /// <summary>Shadow weight of each particle light of a system: safety x ratio x min(1, maxLights / particles), clamped 0..1.</summary>
        internal static float Weight(float safety, float ratio, int maxLights, int particles)
        {
            if (particles <= 0 || maxLights <= 0) return 0f;
            float share = Mathf.Min(1f, (float)maxLights / particles);
            return Mathf.Clamp01(Mathf.Clamp01(safety) * Mathf.Clamp01(ratio) * share);
        }

        /// <summary>A two-valued curve's midpoint (random between two curves / two constants).</summary>
        internal static float TwoValueMid(float a, float b) => 0.5f * (a + b);

        // ============================================================================================ Unity side
        private sealed class Sys
        {
            public ParticleSystem ps; public Transform tr;
            public Color tColor; public float tIntensity, tRange;
            public float ratio; public int maxLights;
            public bool useColor, alphaI, sizeR;
            public ParticleSystem.MinMaxCurve iCurve, rCurve;
            public ParticleSystemSimulationSpace space; public Transform custom;
        }
        private sealed class Med { public Sys[] sys; public float until; }

        private static readonly Dictionary<int, Med> _byMed = new Dictionary<int, Med>();   // mediator instance id -> its light systems
        private static readonly Med[] _watched = new Med[MaxWatched];
        private static int _watchedN;
        private static readonly ParticleSystem.Particle[] _buf = new ParticleSystem.Particle[MaxParticles];
        private static readonly List<ParticleSystem> _tmp = new List<ParticleSystem>();

        // stats (RtDirect's [direct] line)
        internal static int StatMediators, StatSystems, StatSkipShadowed, StatSkipOther, StatRead;

        /// <summary>RtSrcExplosions' EmitGrenade postfix: watch this effect's particle systems for the next WatchSeconds. The first
        /// call for a mediator collects its light systems (a few GetComponentsInChildren, once per effect per raid).</summary>
        internal static void Watch(EFT.Particles.BasicParticleSystemMediator m, float now)
        {
            if (m == null) return;
            Med med;
            int id = m.GetInstanceID();
            if (!_byMed.TryGetValue(id, out med) || med == null)
            {
                med = new Med { sys = Collect(m) };
                if (_byMed.Count >= 64) _byMed.Clear();   // effects are rebuilt per raid; keep the table small
                _byMed[id] = med;
                StatMediators++;
            }
            if (med.sys.Length == 0) return;
            med.until = now + WatchSeconds;
            for (int i = 0; i < _watchedN; i++) if (ReferenceEquals(_watched[i], med)) return;
            if (_watchedN < MaxWatched) { _watched[_watchedN++] = med; return; }
            int k = 0;
            for (int i = 1; i < _watchedN; i++) if (_watched[i].until < _watched[k].until) k = i;
            _watched[k] = med;
        }

        private static Sys[] Collect(EFT.Particles.BasicParticleSystemMediator m)
        {
            var list = new List<Sys>();
            ParticleSystem[] roots = m._particleSystems;
            if (roots == null) return list.ToArray();
            for (int r = 0; r < roots.Length; r++)
            {
                if (roots[r] == null) continue;
                _tmp.Clear();
                roots[r].GetComponentsInChildren(true, _tmp);
                for (int j = 0; j < _tmp.Count; j++)
                {
                    ParticleSystem ps = _tmp[j];
                    if (ps == null) continue;
                    ParticleSystem.LightsModule lm = ps.lights;
                    if (!lm.enabled) continue;
                    Light t = lm.light;
                    if (t == null || (t.type != LightType.Point && t.type != LightType.Spot)) { StatSkipOther++; continue; }
                    if (t.shadows != LightShadows.None) { StatSkipShadowed++; continue; }   // the game shadows it already
                    if (RtDirect.IsIr(t.color) || t.cullingMask == 0) { StatSkipOther++; continue; }
                    ParticleSystem.MainModule main = ps.main;
                    list.Add(new Sys
                    {
                        ps = ps, tr = ps.transform,
                        tColor = t.color, tIntensity = t.intensity, tRange = t.range,
                        ratio = lm.ratio, maxLights = lm.maxLights,
                        useColor = lm.useParticleColor, alphaI = lm.alphaAffectsIntensity, sizeR = lm.sizeAffectsRange,
                        iCurve = lm.intensity, rCurve = lm.range,
                        space = main.simulationSpace, custom = main.customSimulationSpace,
                    });
                    StatSystems++;
                }
            }
            _tmp.Clear();
            return list.ToArray();
        }

        /// <summary>RtDirect.Track (FPS camera OnPreCull): rebuild the lights of every watched system that holds particles into
        /// Cands[0..Count). safety = "Explosion shadow safety".</summary>
        internal static int Gather(float now, float safety)
        {
            Count = 0;
            int o = 0;
            for (int i = 0; i < _watchedN; i++)
            {
                Med med = _watched[i];
                if (med == null || now > med.until) continue;
                _watched[o++] = med;
                for (int s = 0; s < med.sys.Length; s++) ReadSystem(med.sys[s], safety);
            }
            for (int i = o; i < _watchedN; i++) _watched[i] = null;
            _watchedN = o;
            return Count;
        }

        private static void ReadSystem(Sys s, float safety)
        {
            ParticleSystem ps = s.ps;
            if (ps == null) return;
            int alive = ps.particleCount;
            if (alive <= 0) return;
            int n = ps.GetParticles(_buf, MaxParticles);
            if (n <= 0) return;
            float w = Weight(safety, s.ratio, s.maxLights, alive);
            if (!(w > 0f)) return;
            StatRead++;
            Matrix4x4 toWorld = Matrix4x4.identity;
            bool local = false;
            if (s.space == ParticleSystemSimulationSpace.Local && s.tr != null) { toWorld = s.tr.localToWorldMatrix; local = true; }
            else if (s.space == ParticleSystemSimulationSpace.Custom && s.custom != null) { toWorld = s.custom.localToWorldMatrix; local = true; }
            for (int k = 0; k < n && Count < MaxCand; k++)
            {
                ParticleSystem.Particle p = _buf[k];
                float life = p.startLifetime;
                float t = life > 0f ? Mathf.Clamp01(1f - p.remainingLifetime / life) : 0f;
                float ic = Eval(s.iCurve, t), rc = Eval(s.rCurve, t);
                Color pc = s.useColor || s.alphaI ? (Color)p.GetCurrentColor(ps) : Color.white;
                float size = s.sizeR ? p.GetCurrentSize(ps) : 1f;
                Color c; float I, R;
                Reconstruct(s.tColor, s.tIntensity, s.tRange, ic, rc, s.useColor, s.alphaI, s.sizeR, pc, size, out c, out I, out R);
                if (!(I > 0f) || !(R > 0f)) continue;
                Cands[Count++] = new Cand
                {
                    key = ps, seed = p.randomSeed,
                    pos = local ? toWorld.MultiplyPoint3x4(p.position) : p.position,
                    color = c, intensity = I, range = R, weight = w,
                };
            }
        }

        private static float Eval(ParticleSystem.MinMaxCurve c, float t)
        {
            switch (c.mode)
            {
                case ParticleSystemCurveMode.Constant: return c.constant;
                case ParticleSystemCurveMode.TwoConstants: return TwoValueMid(c.constantMin, c.constantMax);
                case ParticleSystemCurveMode.Curve: return c.curve != null ? c.curve.Evaluate(t) * c.curveMultiplier : c.curveMultiplier;
                case ParticleSystemCurveMode.TwoCurves:
                    float a = c.curveMin != null ? c.curveMin.Evaluate(t) : 1f, b = c.curveMax != null ? c.curveMax.Evaluate(t) : 1f;
                    return TwoValueMid(a, b) * c.curveMultiplier;
                default: return 1f;
            }
        }

        /// <summary>Detach / RT off / raid end: forget the watched systems (the mediator table is kept; it is checked per entry).</summary>
        internal static void Reset()
        {
            for (int i = 0; i < _watchedN; i++) _watched[i] = null;
            _watchedN = 0; Count = 0;
            for (int i = 0; i < MaxCand; i++) Cands[i].key = null;
        }

        /// <summary>Raid end: drop the mediator table too (its objects are destroyed with the raid's Effects).</summary>
        internal static void Clear() { Reset(); _byMed.Clear(); }
    }
}
