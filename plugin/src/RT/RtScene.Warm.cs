// RtScene.Warm.cs - 1.4: the RT module's code compiled ahead, in the menu.
//
// Why: Mono compiles a method the first time it runs (JIT). The first raid read of a session ran most of its code for the first
// time inside the read's frames, behind budget checks that cannot see it: Customs, two raids, first read only -
//   the read's first frame 16.2 / 16.3 ms (the read iterator itself, ~4.5 ms to compile offline),
//   the first LOD-group frame 20.7 / 19.4 ms with one 16.2 / 14.9 ms stretch between two budget checks (Consider, RtSceneFilter.Test,
//   the albedo / glow / foliage / dynamic hooks and the budget helpers all compiled at the first LOD group: ~8-12 ms offline),
//   a 15.1 ms door-census frame and the foliage step's first frame (its iterator ~3.4 ms offline);
// the season re-read of the same raids, with the code compiled, had none of them. Offline (Mono 6.12)
// the module's ~1,800 methods compile in ~350 ms; done here at WarmBudgetMs a frame while no read runs (about 3 s of menu
// frames), the raid's frames only run compiled code. MethodHandle.GetFunctionPointer is the runtime's compile call (the same call
// Harmony's Mono backend uses to get a method's native code); nothing is invoked. One log line: "[scene] code compiled ahead ...".
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;

namespace ToastRT
{
    internal static partial class RtScene
    {
        internal const double WarmBudgetMs = 2.0, WarmBudgetRaidMs = 0.5;
        /// Compiled first (the raid-load path: the read, the lamp table, the first frames); then every other type of the namespace.
        internal static readonly string[] WarmFirst =
        {
            "ToastRT.RtScene", "ToastRT.RtSceneFilter", "ToastRT.RtAlbedo", "ToastRT.RtFoliage", "ToastRT.RtTerrain", "ToastRT.RtGlass",
            "ToastRT.RtLamps", "ToastRT.RtGlow", "ToastRT.RtShaftCookie", "ToastRT.RtShafts", "ToastRT.RtFrame", "ToastRT.RtCamera",
            "ToastRT.RtDynamic", "ToastRT.RtSkin", "ToastRT.RtDirect", "ToastRT.RtAreaShadows", "ToastRT.RtReflections", "ToastRT.RtAmbient",
        };

        private static List<MethodBase> _warmList;
        private static int _warmI, _warmFrames, _warmFailed;
        private static double _warmMs, _warmMaxMs;
        private static string _warmMaxName = "";
        private static bool _warmDone;
        internal static bool WarmDone => _warmDone;

        /// RtScene.TickInner, every frame until done: a slice of the list (not while a read runs: the read then compiles what it meets).
        private static void WarmTick()
        {
            if (_warmDone || _phase == Phase.Running) return;
            long t0 = Stopwatch.GetTimestamp();
            try
            {
                if (_warmList == null) _warmList = WarmList(typeof(RtScene).Assembly, "ToastRT", WarmFirst);
                double budget = RaidStarted() ? WarmBudgetRaidMs : WarmBudgetMs;
                while (_warmI < _warmList.Count && Ms(t0) < budget)
                {
                    MethodBase m = _warmList[_warmI++];
                    long t1 = Stopwatch.GetTimestamp();
                    if (!WarmOne(m)) _warmFailed++;
                    double ms = Ms(t1);
                    if (ms > _warmMaxMs) { _warmMaxMs = ms; _warmMaxName = m.DeclaringType.Name + "." + m.Name; }
                }
                if (_warmI >= _warmList.Count)
                {
                    try { RtShaftCookie.Sha(new byte[16]); } catch (Exception) { }   // the cookie hand-over's sha256 code (the runtime library's) too
                    _warmDone = true;
                }
            }
            catch (Exception e) { _warmDone = true; RtModule.Log("[scene] code compile-ahead stopped: " + e.GetType().Name + ": " + e.Message); }
            _warmMs += Ms(t0);
            _warmFrames++;
            if (_warmDone && _warmList != null)
            {
                RtModule.Log("[scene] code compiled ahead (JIT, not run): " + _warmList.Count + " methods of the RT module in " + _warmMs.ToString("F0") + " ms over "
                             + _warmFrames + " frames (largest single method " + _warmMaxMs.ToString("F1") + " ms, " + _warmMaxName + "; " + _warmFailed
                             + " not compiled)" + (_phase == Phase.Waiting && _worldId != 0 ? "; finished while a raid loads" : "; the first raid read runs compiled code"));
                _warmList = null;
            }
        }

        private static double Ms(long t) => (Stopwatch.GetTimestamp() - t) * 1000.0 / Stopwatch.Frequency;

        /// The methods to compile: every concrete, non-generic method and constructor with a body of the namespace's types (nested types
        /// included: iterators, closures), the `first` types (and their nested types) at the front. Pure reflection (tested offline).
        internal static List<MethodBase> WarmList(Assembly asm, string ns, string[] first)
        {
            Type[] types;
            try { types = asm.GetTypes(); }
            catch (ReflectionTypeLoadException e) { types = Array.FindAll(e.Types ?? new Type[0], x => x != null); }
            var order = new List<Type>();
            var seen = new HashSet<Type>();
            foreach (string f in first)
                foreach (Type t in types)
                    if (t != null && (t.FullName == f || (t.FullName != null && t.FullName.StartsWith(f + "+", StringComparison.Ordinal))) && seen.Add(t)) order.Add(t);
            foreach (Type t in types) if (t != null && t.Namespace == ns && seen.Add(t)) order.Add(t);
            const BindingFlags F = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            var list = new List<MethodBase>(2048);
            foreach (Type t in order)
            {
                if (t.ContainsGenericParameters || t.IsInterface) continue;
                MethodInfo[] ms; ConstructorInfo[] cs;
                try { ms = t.GetMethods(F); cs = t.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly); }
                catch (Exception) { continue; }
                foreach (MethodInfo m in ms) if (Compilable(m)) list.Add(m);
                foreach (ConstructorInfo c in cs) if (Compilable(c)) list.Add(c);
            }
            return list;
        }

        /// A method body Mono compiles: not abstract, not generic, not a P/Invoke, internal call or runtime-provided (delegate) method.
        internal static bool Compilable(MethodBase m)
        {
            if (m.IsAbstract || m.ContainsGenericParameters) return false;
            if ((m.Attributes & MethodAttributes.PinvokeImpl) != 0) return false;
            MethodImplAttributes f = m.MethodImplementationFlags;
            if ((f & MethodImplAttributes.InternalCall) != 0 || (f & MethodImplAttributes.CodeTypeMask) == MethodImplAttributes.Runtime) return false;
            return true;
        }

        /// Compile one method (the runtime's JIT through its function pointer; nothing runs). False when the runtime refuses it.
        internal static bool WarmOne(MethodBase m)
        {
            try { m.MethodHandle.GetFunctionPointer(); return true; }
            catch (Exception) { return false; }
        }
    }
}
