using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace GoneToPlaid
{
    // Parts at rest: every tick every pawn goes through its verbs (each attack it has), its built-in verbs, stun,
    // stagger and stance. For one that isn't fighting all of that does nothing, but finding that out opens a dozen
    // objects all over memory. Here, when a pawn's parts are seen to be at rest, a mark is set for it (one byte, by its
    // number) and the next ticks pass them by; whatever can start one of them (a burst, a warm-up, an effect, a stun, a
    // stagger, a new stance) takes the mark away first. Every pawn is looked at in full again every 60 ticks: if one is
    // found awake without having been woken, this is switched off for the session.
    [HarmonyPatch(typeof(Pawn), "Tick")]
    public static class RestingParts
    {
        static byte[] rest = new byte[1 << 16]; static Game game; static bool off; static string offWhy;
        static int tick = -1; static bool on; static int othersChecked = -1; static bool others;
        public static long passed, full, put, woken, late;
        static readonly AccessTools.FieldRef<VerbTracker, List<Verb>> verbsOf = AccessTools.FieldRefAccess<VerbTracker, List<Verb>>("verbs");
        static readonly AccessTools.FieldRef<StunHandler, int> stunTicks = AccessTools.FieldRefAccess<StunHandler, int>("stunTicksLeft");
        static readonly AccessTools.FieldRef<StunHandler, Effecter> stunEffect = AccessTools.FieldRefAccess<StunHandler, Effecter>("empEffecter");
        static readonly AccessTools.FieldRef<StunHandler, bool> stunEmp = AccessTools.FieldRefAccess<StunHandler, bool>("stunFromEMP");
        static readonly AccessTools.FieldRef<StunHandler, bool> stunTurn = AccessTools.FieldRefAccess<StunHandler, bool>("disableRotation");
        static readonly AccessTools.FieldRef<StunHandler, Dictionary<DamageDef, int>> stunAdapt = AccessTools.FieldRefAccess<StunHandler, Dictionary<DamageDef, int>>("adaptationTicksLeft");
        static readonly AccessTools.FieldRef<StaggerHandler, int> stagTicks = AccessTools.FieldRefAccess<StaggerHandler, int>("staggerTicksLeft");
        static readonly AccessTools.FieldRef<StaggerHandler, int> stagEffectTicks = AccessTools.FieldRefAccess<StaggerHandler, int>("staggerEffectTicksLeft");
        static readonly AccessTools.FieldRef<StaggerHandler, Effecter> stagEffect = AccessTools.FieldRefAccess<StaggerHandler, Effecter>("effecter");
        static readonly AccessTools.FieldRef<Verb, List<Tuple<Effecter, TargetInfo, TargetInfo>>> effectsOf = AccessTools.FieldRefAccess<Verb, List<Tuple<Effecter, TargetInfo, TargetInfo>>>("maintainedEffecters");
        static readonly Dictionary<Type, bool> plain = new Dictionary<Type, bool>();

        public static void Forget() { game = null; tick = -1; if (rest.Length > 1 << 20) rest = new byte[1 << 16]; else Array.Clear(rest, 0, rest.Length); }
        public static void ResetCounters() { passed = full = put = woken = 0; }

        static bool OthersPatchIt()
        {
            int f = Time.frameCount;
            if (othersChecked >= 0 && f - othersChecked < 600) return others;
            othersChecked = f;
            others = Optimizations.OthersPatch(AccessTools.Method(typeof(Verb), nameof(Verb.VerbTick)))
                || Optimizations.OthersPatch(AccessTools.Method(typeof(VerbTracker), nameof(VerbTracker.VerbsTick)))
                || Optimizations.OthersPatch(AccessTools.Method(typeof(Pawn_NativeVerbs), nameof(Pawn_NativeVerbs.NativeVerbsTick)))
                || Optimizations.OthersPatch(AccessTools.Method(typeof(Pawn_StanceTracker), nameof(Pawn_StanceTracker.StanceTrackerTick)))
                || Optimizations.OthersPatch(AccessTools.Method(typeof(StunHandler), nameof(StunHandler.StunHandlerTick)))
                || Optimizations.OthersPatch(AccessTools.Method(typeof(StaggerHandler), nameof(StaggerHandler.StaggerHandlerTick)))
                || Optimizations.OthersPatch(AccessTools.PropertyGetter(typeof(Pawn_StanceTracker), nameof(Pawn_StanceTracker.FullBodyBusy)));
            return others;
        }

        static void NewTick(int now)
        {
            if (!ReferenceEquals(game, Current.Game)) { Forget(); game = Current.Game; }
            tick = now;
            on = !off && (PlaidMod.Settings.speedResting || PlaidMod.Settings.speedPawnTick && MapWork.Has(MapWork.Pawns)) && !OthersPatchIt();
        }

        // at rest now, and not this pawn's turn to be looked at in full?
        static bool Pass(Pawn p)
        {
            int now = Find.TickManager.TicksGame;
            if (now != tick) NewTick(now);
            if (!on) return false;
            int id = p.thingIDNumber;
            return (uint)id < (uint)rest.Length && (rest[id] & 1) != 0 && (now + id) % 60 != 0;
        }

        static void Verbs(VerbTracker v, Pawn p) { if (Pass(p)) { passed++; return; } full++; v.VerbsTick(); }
        static void Natives(Pawn_NativeVerbs v, Pawn p) { if (Pass(p)) return; v.NativeVerbsTick(); }
        static void Stances(Pawn_StanceTracker s, Pawn p)
        {
            if (Pass(p)) return;
            int id = p.thingIDNumber;
            bool marked = on && (uint)id < (uint)rest.Length && (rest[id] & 1) != 0;
            if (marked && !AtRest(p))
            {
                late++; off = true; on = false; offWhy = p + " was awake without having been woken";
                Log.Warning("[Gone to Plaid] Passing by parts at rest switched off for this session: " + offWhy);
            }
            s.StanceTrackerTick();
            if (!on || id < 0 || id > 64 << 20) return;
            if (!AtRest(p)) return;
            if (id >= rest.Length) Array.Resize(ref rest, Math.Max(id + 1, rest.Length * 2));
            if ((rest[id] & 1) == 0) { rest[id] |= 1; put++; }
        }
        // the marks, for PawnTick: bit 1 is this class's own, the others are the other parts of a pawn (see there)
        internal static byte Of(int id) => (uint)id < (uint)rest.Length ? rest[id] : (byte)0;
        internal static void Set(int id, byte bit) { if (id < 0 || id > 64 << 20) return; if (id >= rest.Length) Array.Resize(ref rest, Math.Max(id + 1, rest.Length * 2)); rest[id] |= bit; }
        internal static void Clear(int id, byte bit) { if ((uint)id < (uint)rest.Length && (rest[id] & bit) != 0) rest[id] &= (byte)~bit; }
        internal static bool Passes(Pawn p, int id, int now, bool full) { if (now != tick) NewTick(now); return on && !full && (uint)id < (uint)rest.Length && (rest[id] & 1) != 0; }
        internal static void Begin(int now) { if (now != tick || !ReferenceEquals(game, Current.Game)) NewTick(now); }
        internal static void StancesOf(Pawn_StanceTracker s, Pawn p) => Stances(s, p);

        static bool PlainVerb(Verb v)
        {
            var t = v.GetType();
            if (!plain.TryGetValue(t, out var ok)) plain[t] = ok = AccessTools.Method(t, nameof(Verb.VerbTick))?.DeclaringType == typeof(Verb);
            return ok;
        }
        internal static bool Quiet(VerbTracker vt)
        {
            if (vt == null) return false;
            if (vt.GetType() != typeof(VerbTracker)) return false;
            var l = verbsOf(vt);
            if (l == null) return true;
            for (int i = 0; i < l.Count; i++) { var v = l[i]; if (v.state == VerbState.Bursting || effectsOf(v).Count > 0 || !PlainVerb(v)) return false; }
            return true;
        }
        static bool AtRest(Pawn p)
        {
            var s = p.stances;
            if (s == null || s.curStance == null || s.curStance.GetType() != typeof(Stance_Mobile)) return false;
            var st = s.stunner; var sg = s.stagger;
            if (st == null || sg == null || stunTicks(st) > 0 || stunEffect(st) != null || stunEmp(st) || stunTurn(st) || stunAdapt(st).Count > 0 || st.Hypnotized) return false;
            if (stagTicks(sg) > 0 || stagEffectTicks(sg) > 0 || stagEffect(sg) != null) return false;
            return Quiet(p.verbTracker) && Quiet(p.natives?.verbTracker);
        }

        internal static void Wake(Thing t)
        {
            if (t is Pawn p) { int id = p.thingIDNumber; if ((uint)id < (uint)rest.Length && (rest[id] & 5) != 0) { rest[id] &= 0xfa; woken++; } }
        }
        static void WakeAll() { Array.Clear(rest, 0, rest.Length); }

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
        {
            var l = new List<CodeInstruction>(code); var r = new List<CodeInstruction>(); int done = 0;
            var a = AccessTools.Method(typeof(VerbTracker), nameof(VerbTracker.VerbsTick)); var b = AccessTools.Method(typeof(Pawn_NativeVerbs), nameof(Pawn_NativeVerbs.NativeVerbsTick)); var c = AccessTools.Method(typeof(Pawn_StanceTracker), nameof(Pawn_StanceTracker.StanceTrackerTick));
            foreach (var i in l)
            {
                string to = i.Calls(a) ? nameof(Verbs) : i.Calls(b) ? nameof(Natives) : i.Calls(c) ? nameof(Stances) : null;
                if (to == null) { r.Add(i); continue; }
                r.Add(new CodeInstruction(OpCodes.Ldarg_0) { labels = i.labels, blocks = i.blocks });
                r.Add(new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(RestingParts), to))); done++;
            }
            if (done != 3) { Log.Warning("[Gone to Plaid] Parts at rest: the game's code looks different here (" + done + " places); left as it is."); return l; }
            return r;
        }

        // ---------------- what wakes them ----------------
        [HarmonyPatch]
        static class Patch_Verbs
        {
            static IEnumerable<MethodBase> TargetMethods()
            {
                yield return AccessTools.Method(typeof(Verb), "TryCastNextBurstShot");
                foreach (var t in new[] { typeof(Verb) }.Concat(typeof(Verb).AllSubclasses())) { var m = AccessTools.DeclaredMethod(t, nameof(Verb.WarmupComplete)); if (m != null && !m.IsAbstract) yield return m; }
                foreach (var m in AccessTools.GetDeclaredMethods(typeof(Verb))) if (m.Name == nameof(Verb.AddEffecterToMaintain)) yield return m;
            }
            static void Prefix(Verb __instance) => Wake(__instance.caster);
        }
        [HarmonyPatch]
        static class Patch_Stun
        {
            static IEnumerable<MethodBase> TargetMethods() { foreach (var n in new[] { nameof(StunHandler.StunFor), nameof(StunHandler.StopStun), nameof(StunHandler.Notify_DamageApplied) }) yield return AccessTools.Method(typeof(StunHandler), n); }
            static void Prefix(StunHandler __instance) => Wake(__instance.parent);
        }
        [HarmonyPatch]
        static class Patch_Stagger
        {
            static IEnumerable<MethodBase> TargetMethods() { foreach (var n in new[] { nameof(StaggerHandler.StaggerFor), nameof(StaggerHandler.Notify_BulletImpact) }) yield return AccessTools.Method(typeof(StaggerHandler), n); }
            static void Prefix(StaggerHandler __instance) => Wake(__instance.parent);
        }
        [HarmonyPatch(typeof(Pawn_StanceTracker), nameof(Pawn_StanceTracker.SetStance))]
        static class Patch_Stance { static void Prefix(Pawn_StanceTracker __instance) => Wake(__instance.pawn); }
        // a hypnosis starting or ending (Anomaly): everyone is looked at again
        [HarmonyPatch]
        static class Patch_Hypnosis
        {
            static bool Prepare() => Targets().Any();
            static IEnumerable<MethodBase> Targets() => AccessTools.GetDeclaredMethods(typeof(GameComponent_Anomaly)).Where(m => m.Name == "Hypnotize" || m.Name == "EndHypnotize");
            static IEnumerable<MethodBase> TargetMethods() => Targets();
            static void Prefix() => WakeAll();
        }

        public static string Describe() => $"pawns' parts at rest passed by {passed:N0} times, gone through {full:N0} (put to rest {put:N0}, woken {woken:N0}), found awake unasked {late}" + (off ? " (switched off: " + offWhy + ")" : "");
    }
}
