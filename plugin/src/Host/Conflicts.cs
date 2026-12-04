// Other mods on the game methods SPT-Redstone patches, found by their Harmony patches (no mod is known by name: the notice names
// the other mod by the Harmony id it registered, read at run time). Plugin.Awake calls Check() once; the check runs on the first
// frame (BepInEx ThreadingHelper), when every plugin has loaded and patched, before the FSR module starts its native side (it
// waits for Ran). Older builds of this mod are not conflicts but are refused by the start guard (Prereq.Blocker).
// The rule (pure, test/ModuleTest.cs runs it with fake owner lists):
//   - SSAAImpl.TryRenderFSR3: a prefix or transpiler of another owner = that mod also replaces the game's FSR 3 pass. FSR 4 steps
//     aside for the session (Redstone.Fsr.Availability.Conflict); one notice names that mod (its Harmony id).
//   - SSAA.Switch, CameraManager.SetFSR3 (render size): a prefix or transpiler of another owner gets a notice only; FSR 4 keeps
//     running and Modes.CheckRendered guards the ratio.
//   - postfixes and finalizers never conflict; RT's own targets are only logged (SharedTargets).
// Per conflict: one Warning line (source "SPT-Redstone"), a note on the FSR module's read-only F12 Status, Notices.Once, and a
// short name in Summary (read by the overlay).
using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;

namespace Redstone
{
    internal sealed class Conflict
    {
        public string Key;          // Notices key ("conflict.<target>")
        public string Module;       // affected module id (Modules.*)
        public string Short;        // for Summary
        public string Text;         // the warning / notice / status text
        public string Owner;        // the other mod's Harmony id
        public bool TurnsOff;       // the module steps aside for the session (not only a warning)
    }

    internal static class Conflicts
    {
        /// <summary>"" when there is no conflict, else e.g. "Harmony id x.y". Written on the first frame.</summary>
        internal static string Summary = "";
        internal static List<Conflict> Found = new List<Conflict>();
        /// <summary>The first-frame check has run (the FSR module waits for it before its native start).</summary>
        internal static bool Ran;

        // the patched game methods the rule looks at (the FSR module's Harmony targets, src/FSR/Plugin.cs InstallPatches)
        internal const string RenderTarget = "SSAAImpl.TryRenderFSR3", SwitchTarget = "SSAA.Switch", SetFsr3Target = "CameraManager.SetFSR3";

        private static bool _scheduled;

        /// <summary>Plugin.Awake, after the modules started. Never throws.</summary>
        internal static void Check()
        {
            if (_scheduled) return;
            _scheduled = true;
            try
            {
                if (ThreadingHelper.Instance != null) { ThreadingHelper.Instance.StartSyncInvoke(Run); return; }
            }
            catch (Exception) { }
            Run();   // no ThreadingHelper: check what is patched now
        }

        private static void Run()
        {
            try
            {
                bool fsrActive = Active(Modules.Fsr, ReadStatus);
                var patches = new Dictionary<string, KeyValuePair<string, string>[]>(StringComparer.Ordinal)
                {
                    { RenderTarget, PatchKinds(AccessTools.Method(typeof(SSAAImpl), "TryRenderFSR3", new[] { typeof(UnityEngine.RenderTexture), typeof(UnityEngine.RenderTexture), typeof(UnityEngine.Rendering.CommandBuffer) })) },
                    { SwitchTarget, PatchKinds(AccessTools.Method(typeof(SSAA), "Switch", new[] { typeof(float) })) },
                    { SetFsr3Target, PatchKinds(AccessTools.Method(typeof(EFT.CameraControl.CameraManager), "SetFSR3", new[] { typeof(EFT.Settings.Graphics.EFSR3Mode) })) },
                };
                Found = Detect(fsrActive, patches);
                var names = new List<string>();
                foreach (Conflict c in Found)
                {
                    if (!names.Contains(c.Short)) names.Add(c.Short);
                    if (c.TurnsOff && c.Module == Modules.Fsr)
                    {
                        Fsr.Availability.ConflictOwner = c.Owner;
                        Fsr.Availability.Conflict = true;   // FSR 4 steps aside: Fsr4MayRun is false from now on
                    }
                    Log("[conflicts] " + c.Text);
                    AppendStatus(c.Module, "conflict: " + c.Text);
                    try { Notices.Once(c.Key, c.Text); } catch (Exception) { }
                }
                Summary = string.Join("; ", names.ToArray());
                if (Found.Count == 0 && Plugin.Log != null) Plugin.Log.LogInfo("[conflicts] none found");
            }
            catch (Exception e) { if (Plugin.Log != null) Plugin.Log.LogWarning("[conflicts] check failed (" + e.GetType().Name + ": " + e.Message + "); nothing is changed"); }

            try
            {
                string shared = SharedTargets(PatchOwners());
                if (shared != null && Plugin.Log != null)
                    Plugin.Log.LogInfo("[conflicts] other mods also patch these SPT-Redstone targets (usually fine; check here first if one misbehaves): " + shared);
            }
            catch (Exception e) { if (Plugin.Log != null) Plugin.Log.LogInfo("[conflicts] Harmony owners not readable: " + e.Message); }
            Ran = true;
        }

        // ------------------------------------------------------------------ pure detection

        /// <summary>The conflicts of this session. fsrActive = the FSR module started and is not idle (an idle FSR part patches
        /// nothing). patches = for each target (RenderTarget, SwitchTarget, SetFsr3Target) its patches as (Harmony owner, kind) with
        /// kind "prefix", "postfix", "transpiler" or "finalizer". Never throws.</summary>
        internal static List<Conflict> Detect(bool fsrActive, IDictionary<string, KeyValuePair<string, string>[]> patches)
        {
            var list = new List<Conflict>();
            try
            {
                if (!fsrActive || patches == null) return list;
                KeyValuePair<string, string>[] p;
                if (patches.TryGetValue(RenderTarget, out p))
                    foreach (string owner in ForeignReplacers(p))
                        list.Add(new Conflict
                        {
                            Key = "conflict." + RenderTarget, Module = Modules.Fsr, Short = "Harmony id " + owner, Owner = owner, TurnsOff = true,
                            Text = "FSR 4 is off: " + Fsr.FsrRules.ConflictReason(owner) + ".",
                        });
                foreach (string target in new[] { SwitchTarget, SetFsr3Target })
                    if (patches.TryGetValue(target, out p))
                        foreach (string owner in ForeignReplacers(p))
                            list.Add(new Conflict
                            {
                                Key = "conflict." + target, Module = Modules.Fsr, Short = "Harmony id " + owner, Owner = owner, TurnsOff = false,
                                Text = "another mod (Harmony id " + owner + ") also changes the game's render size (" + target + "). FSR 4 keeps running; " +
                                       "if the picture looks wrong, remove one of the two.",
                            });
            }
            catch (Exception) { }
            return list;
        }

        /// <summary>The owners outside OwnHarmonyIds that have a prefix or a transpiler (distinct, in order of appearance).</summary>
        internal static List<string> ForeignReplacers(IEnumerable<KeyValuePair<string, string>> patches)
        {
            var r = new List<string>();
            if (patches == null) return r;
            foreach (var kv in patches)
            {
                string owner = kv.Key, kind = kv.Value;
                if (string.IsNullOrEmpty(owner) || Array.IndexOf(OwnHarmonyIds, owner) >= 0) continue;
                if (kind != "prefix" && kind != "transpiler") continue;
                if (!r.Contains(owner)) r.Add(owner);
            }
            return r;
        }

        /// Started and not idle.
        private static bool Active(string id, Func<string, string> status)
        {
            string s = status != null ? status(id) : null;
            return s != null && s.StartsWith("active", StringComparison.Ordinal);
        }

        /// <summary>SPT-Redstone's Harmony ids.</summary>
        internal static readonly string[] OwnHarmonyIds =
        {
            Fsr.Plugin.Guid,               // FSR/Plugin.cs InstallPatches and FSR/FgMenu.cs ("spt.redstone.fsr")
            ToastRT.RtModule.HarmonyId,    // RT/RtModule.cs ("toast.rt", AmbientLight.SetSH postfix)
            ToastRT.RtMenu.HarmonyId,      // RT/RtMenu.cs ("toast.rt.menu", the Graphics menu rows)
        };

        /// <summary>"Type.Method (owner, owner); ..." for each patched method that has an own owner and other owners, or null.</summary>
        internal static string SharedTargets(IEnumerable<KeyValuePair<string, IEnumerable<string>>> methodOwners)
        {
            var parts = new List<string>();
            foreach (var kv in methodOwners)
            {
                bool own = false; var others = new List<string>();
                foreach (string o in kv.Value)
                {
                    if (Array.IndexOf(OwnHarmonyIds, o) >= 0) own = true;
                    else if (o != null && !others.Contains(o)) others.Add(o);
                }
                if (own && others.Count > 0) parts.Add(kv.Key + " (" + string.Join(", ", others.ToArray()) + ")");
            }
            parts.Sort(StringComparer.Ordinal);
            return parts.Count > 0 ? string.Join("; ", parts.ToArray()) : null;
        }

        // ------------------------------------------------------------------ game side

        /// <summary>(owner, kind) of every patch on a method; empty when the method is missing or not patched.</summary>
        private static KeyValuePair<string, string>[] PatchKinds(MethodBase m)
        {
            var r = new List<KeyValuePair<string, string>>();
            if (m == null) return r.ToArray();
            Patches p = Harmony.GetPatchInfo(m);
            if (p == null) return r.ToArray();
            foreach (Patch x in p.Prefixes) r.Add(new KeyValuePair<string, string>(x.owner, "prefix"));
            foreach (Patch x in p.Postfixes) r.Add(new KeyValuePair<string, string>(x.owner, "postfix"));
            foreach (Patch x in p.Transpilers) r.Add(new KeyValuePair<string, string>(x.owner, "transpiler"));
            foreach (Patch x in p.Finalizers) r.Add(new KeyValuePair<string, string>(x.owner, "finalizer"));
            return r.ToArray();
        }

        private static IEnumerable<KeyValuePair<string, IEnumerable<string>>> PatchOwners()
        {
            var list = new List<KeyValuePair<string, IEnumerable<string>>>();
            foreach (var mb in Harmony.GetAllPatchedMethods())
            {
                Patches p = Harmony.GetPatchInfo(mb);
                if (p == null || p.Owners == null) continue;
                list.Add(new KeyValuePair<string, IEnumerable<string>>((mb.DeclaringType != null ? mb.DeclaringType.Name + "." : "") + mb.Name, p.Owners));
            }
            return list;
        }

        private static ConfigDefinition StatusDef(string id) => new ConfigDefinition(Modules.Get(id).StatusSection, "Status");   // bound in Plugin.BindHost

        private static string ReadStatus(string id)
        {
            try
            {
                ConfigFile c = Plugin.SharedConfig; ConfigDefinition d = StatusDef(id);
                return c != null && c.ContainsKey(d) ? c[d].BoxedValue as string : null;
            }
            catch (Exception) { return null; }
        }

        private static void AppendStatus(string id, string note)
        {
            string s = ReadStatus(id);
            if (s == null || s.Contains(note)) return;
            Plugin.SetStatus(id, s + "; " + note);
        }

        private static void Log(string text) { if (Plugin.Log != null) Plugin.Log.LogWarning(text); }
    }
}
