using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;
using Verse.Profile;

namespace GoneToPlaid
{
    // Questions that grow with the number of people on the map: found in the fight of four groups of 350.
    static class Crowd
    {
        internal static bool OnMain => System.Threading.Thread.CurrentThread.ManagedThreadId == SpeedCaches.mainThread;
        // the class whose code really runs for an overridable function
        internal static Type Runs(Type t, string name) { for (; t != null; t = t.BaseType) if (t.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly).Any(m => m.Name == name)) return t; return null; }
        internal static MethodInfo Own(Type t, string name) => AccessTools.DeclaredMethod(t, name);
        internal static IEnumerable<CodeInstruction> Replace(IEnumerable<CodeInstruction> code, string where, params (MethodInfo from, CodeInstruction[] to)[] swaps)
        {
            var list = code.ToList(); var seen = new int[swaps.Length]; var r = new List<CodeInstruction>(list.Count + 8);
            foreach (var c in list)
            {
                int k = Array.FindIndex(swaps, s => c.Calls(s.from)); if (k < 0) { r.Add(c); continue; }
                seen[k]++; var to = swaps[k].to; for (int i = 0; i < to.Length; i++) { var n = new CodeInstruction(to[i].opcode, to[i].operand); if (i == 0) { n.labels = c.labels; n.blocks = c.blocks; } r.Add(n); }
            }
            for (int i = 0; i < seen.Length; i++) if (seen[i] != 1) throw new Exception(where + " looks different than expected (" + swaps[i].from?.Name + " " + seen[i] + " times)");
            return r;
        }
    }

    // ------------------------------------------------------------------------------------------------------------------------------
    // "Something happened" (a shot, a body seen, a plant sown, a meal eaten): the game goes through every pawn on the map and asks every
    // belief of each whether it minds. Which kinds of happenings a belief can mind at all stands in the beliefs' definitions, so it is
    // looked up once: who minds doing it himself, who minds hearing of it, who counts it. Nobody is asked about the rest. A belief part
    // of another mod with code of its own is always asked.
    public static class EventsHeard
    {
        const byte Took = 1, Heard = 2, Counted = 4, All = 7;
        static byte[] needs; static readonly List<Pawn> nobody = new List<Pawn>(); static readonly Ideo[] none = new Ideo[0];
        public static long events, walks, spared, pawnsSpared; public static string why = "";

        static byte Need(HistoryEventDef d) { if (d == null || !MapWork.Has(MapWork.Events)) return All; var n = needs; if (n == null || n.Length != DefDatabase<HistoryEventDef>.DefCount) n = Build(); return (uint)d.index < (uint)n.Length ? n[d.index] : All; }
        internal static byte[] Build()
        {
            var n = new byte[DefDatabase<HistoryEventDef>.DefCount]; byte every = 0; why = "";
            void For(HistoryEventDef d, byte b) { if (d != null && (uint)d.index < (uint)n.Length) n[d.index] |= b; }
            void Any(byte b, string w) { if ((every & b) == 0) why += (why == "" ? "" : ", ") + w; every |= b; }
            foreach (var p in DefDatabase<PreceptDef>.AllDefsListForReading)
            {
                if (p.preceptClass != null && Crowd.Runs(p.preceptClass, nameof(Precept.Notify_HistoryEvent)) != typeof(Precept)) Any(Counted, p.preceptClass.Name);
                if (p.comps == null) continue;
                foreach (var c in p.comps)
                {
                    if (c == null) continue; var t = c.GetType();
                    var a = Crowd.Runs(t, nameof(PreceptComp.Notify_MemberTookAction)); if (a == typeof(PreceptComp_SelfTookMemoryThought)) For(((PreceptComp_SelfTookMemoryThought)c).eventDef, Took); else if (a != typeof(PreceptComp)) Any(Took, t.Name);
                    var b = Crowd.Runs(t, nameof(PreceptComp.Notify_MemberWitnessedAction)); if (b == typeof(PreceptComp_KnowsMemoryThought)) For(((PreceptComp_KnowsMemoryThought)c).eventDef, Heard); else if (b != typeof(PreceptComp)) Any(Heard, t.Name);
                    var h = Crowd.Runs(t, nameof(PreceptComp.Notify_HistoryEvent)); if (h == typeof(PreceptComp_DevelopmentPoints)) For(((PreceptComp_DevelopmentPoints)c).eventDef, Counted); else if (h != typeof(PreceptComp)) Any(Counted, t.Name);
                }
            }
            // somebody else's patch on what the game does with it: everybody is asked as before
            void Patched(byte b, Type t, string m) { var x = Crowd.Own(t, m); if (x == null || Optimizations.OthersPatch(x)) Any(b, "a patch on " + t.Name + "." + m); }
            Patched(Took, typeof(Ideo), nameof(Ideo.Notify_MemberTookAction)); Patched(Took, typeof(PreceptComp), nameof(PreceptComp.Notify_MemberTookAction)); Patched(Took, typeof(PreceptComp_SelfTookMemoryThought), nameof(PreceptComp.Notify_MemberTookAction));
            Patched(Heard, typeof(Ideo), nameof(Ideo.Notify_MemberKnows)); Patched(Heard, typeof(PreceptComp), nameof(PreceptComp.Notify_MemberWitnessedAction)); Patched(Heard, typeof(PreceptComp_KnowsMemoryThought), nameof(PreceptComp.Notify_MemberWitnessedAction));
            Patched(Counted, typeof(Precept), nameof(Precept.Notify_HistoryEvent)); Patched(Counted, typeof(PreceptComp), nameof(PreceptComp.Notify_HistoryEvent)); Patched(Counted, typeof(PreceptComp_DevelopmentPoints), nameof(PreceptComp.Notify_HistoryEvent));
            if (every != 0) for (int i = 0; i < n.Length; i++) n[i] |= every; return needs = n;
        }
        public static void Forget() => needs = null;

        static void MemberTook(Ideo ideo, HistoryEvent ev, bool self) { events++; if ((Need(ev.def) & Took) != 0) ideo.Notify_MemberTookAction(ev, self); }
        static IReadOnlyList<Pawn> OnTheMap(MapPawns m, ref HistoryEvent ev) { if ((Need(ev.def) & Heard) != 0) { walks++; return m.AllPawnsSpawned; } spared++; pawnsSpared += m.AllPawnsSpawnedCount; return nobody; }
        static List<Pawn> Everywhere(ref HistoryEvent ev) { if ((Need(ev.def) & Heard) != 0) { walks++; return PawnsFinder.AllMapsCaravansAndTravellingTransporters_Alive_FreeColonists; } spared++; return nobody; }
        static IEnumerable<Ideo> OfThePlayer(FactionIdeosTracker t, ref HistoryEvent ev) => (Need(ev.def) & Counted) != 0 ? t.AllIdeos : none;

        [HarmonyPatch(typeof(IdeoUtility), nameof(IdeoUtility.Notify_HistoryEvent))]
        static class Patch_Event
        {
            static bool Prepare() => PlaidMod.Settings.speedEvents;
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
            {
                CodeInstruction Ev() => new CodeInstruction(OpCodes.Ldarga_S, (byte)0); CodeInstruction To(string n) => new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(EventsHeard), n));
                return Crowd.Replace(code, "IdeoUtility.Notify_HistoryEvent",
                    (AccessTools.Method(typeof(Ideo), nameof(Ideo.Notify_MemberTookAction)), new[] { To(nameof(MemberTook)) }),
                    (AccessTools.PropertyGetter(typeof(MapPawns), nameof(MapPawns.AllPawnsSpawned)), new[] { Ev(), To(nameof(OnTheMap)) }),
                    (AccessTools.PropertyGetter(typeof(PawnsFinder), nameof(PawnsFinder.AllMapsCaravansAndTravellingTransporters_Alive_FreeColonists)), new[] { Ev(), To(nameof(Everywhere)) }),
                    (AccessTools.PropertyGetter(typeof(FactionIdeosTracker), nameof(FactionIdeosTracker.AllIdeos)), new[] { Ev(), To(nameof(OfThePlayer)) }));
            }
        }
        public static void Zero() { events = walks = spared = pawnsSpared = 0; }
        public static string Report() { var n = needs; return $"events: {events:N0} told, everybody asked {walks:N0} times, nobody had to be asked {spared:N0} times ({pawnsSpared:N0} people spared)" + (n == null ? "" : $"; of {n.Length} kinds {n.Count(x => (x & Heard) != 0)} are minded by others, {n.Count(x => (x & Took) != 0)} by the one who did it, {n.Count(x => (x & Counted) != 0)} counted") + (why == "" ? "" : "; always asked because of " + why); }
    }

    // ------------------------------------------------------------------------------------------------------------------------------
    // Thoughts that come from the situation: for every person, now and then, the game tries every kind there is, and for an opinion of somebody
    // every kind there is about others. Most of these kinds belong to beliefs, and say no at once to anybody whose beliefs don't have them (the
    // game asks the list ThoughtWorker_Precept looks in: Ideo.cachedPossibleSituationalThoughts). So each set of beliefs gets its own shorter list,
    // in the same order. Thirteen kinds of the game about others also say no to strangers; those are left out for two people who don't know each other.
    public static class BeliefThoughts
    {
        sealed class Lists { public List<ThoughtDef> mood, known, stranger; public List<ThoughtDef> ofMood, ofSocial; }
        static ConditionalWeakTable<Ideo, Lists> lists = new ConditionalWeakTable<Ideo, Lists>(); static Lists godless; static List<ThoughtDef> madeMood, madeSocial; static int madeMoodN, madeSocialN; static byte[] moodKind, socialKind;
        public static long moods, moodsLeftOut, opinions, strangers, opinionsLeftOut, compared, wrong; public static string firstWrong = ""; static bool off; public static bool Every;
        // the game's kinds about others that ask "do they know each other?" before they can say yes (read in the game's code, one by one)
        static readonly string[] knowing = { "AnnoyingVoice", "BodyPuristDisgust", "CreepyBreathing", "Disfigured", "Drunk", "Ghoul", "Joyous", "Man", "Pretty", "TeetotalerVsAddict", "TranshumanistAppreciation", "Ugly", "Woman" };
        static bool Plain(ThoughtDef d, out Type t)
        {
            t = d.Worker?.GetType(); if (t == null || d.invert) return false; foreach (var n in new[] { "FailState", nameof(ThoughtWorker.CurrentState), nameof(ThoughtWorker.CurrentSocialState), "PostProcessedState" }) if (Crowd.Runs(t, n) != typeof(ThoughtWorker)) return false; return true;
        }
        static void Kinds()
        {
            madeMood = ThoughtUtility.situationalNonSocialThoughtDefs; madeSocial = ThoughtUtility.situationalSocialThoughtDefs; madeMoodN = madeMood.Count; madeSocialN = madeSocial.Count; lists = new ConditionalWeakTable<Ideo, Lists>(); godless = null;
            moodKind = new byte[madeMoodN]; socialKind = new byte[madeSocialN]; bool Free(Type t, string m) { var x = Crowd.Own(t, m); return x != null && !Optimizations.OthersPatch(x); }
            bool frame = Free(typeof(ThoughtWorker), "FailState") && Free(typeof(ThoughtWorker), nameof(ThoughtWorker.CurrentState)) && Free(typeof(ThoughtWorker), nameof(ThoughtWorker.CurrentSocialState)) && Free(typeof(ThoughtWorker), "PostProcessedState");
            if (!frame) return; bool moodFree = Free(typeof(ThoughtWorker_Precept), "CurrentStateInternal") && Free(typeof(SituationalThoughtHandler), "TryCreateThought"), socialFree = Free(typeof(SituationalThoughtHandler), "TryCreateSocialThought"), beliefFree = socialFree && Free(typeof(ThoughtWorker_Precept_Social), "CurrentSocialStateInternal");
            if (moodFree) for (int i = 0; i < madeMoodN; i++) if (Plain(madeMood[i], out var t) && Crowd.Runs(t, "CurrentStateInternal") == typeof(ThoughtWorker_Precept)) moodKind[i] = 1;
            var strangersNo = new HashSet<Type>(knowing.Select(k => typeof(ThoughtWorker).Assembly.GetType("RimWorld.ThoughtWorker_" + k)).Where(t => t != null));
            if (socialFree) for (int i = 0; i < madeSocialN; i++) if (Plain(madeSocial[i], out var t)) { var r = Crowd.Runs(t, "CurrentSocialStateInternal"); if (r == typeof(ThoughtWorker_Precept_Social)) { if (beliefFree) socialKind[i] = 1; } else if (r == t && strangersNo.Contains(t) && Free(t, "CurrentSocialStateInternal")) socialKind[i] = 2; }
        }
        static readonly Func<SituationalThoughtHandler, ThoughtDef, Thought_Situational> tryMood = AccessTools.MethodDelegate<Func<SituationalThoughtHandler, ThoughtDef, Thought_Situational>>(AccessTools.Method(typeof(SituationalThoughtHandler), "TryCreateThought"));
        static readonly Func<SituationalThoughtHandler, ThoughtDef, Pawn, Thought_SituationalSocial> tryOther = AccessTools.MethodDelegate<Func<SituationalThoughtHandler, ThoughtDef, Pawn, Thought_SituationalSocial>>(AccessTools.Method(typeof(SituationalThoughtHandler), "TryCreateSocialThought"));
        static bool Ready() { if (moodKind == null || !ReferenceEquals(madeMood, ThoughtUtility.situationalNonSocialThoughtDefs) || !ReferenceEquals(madeSocial, ThoughtUtility.situationalSocialThoughtDefs) || madeMood.Count != madeMoodN || madeSocial.Count != madeSocialN) { if (ThoughtUtility.situationalNonSocialThoughtDefs == null || ThoughtUtility.situationalSocialThoughtDefs == null) return false; Kinds(); } return true; }
        static Lists Make(Ideo ideo)
        {
            var has = ideo?.cachedPossibleSituationalThoughts; var l = new Lists { mood = new List<ThoughtDef>(), known = new List<ThoughtDef>(), stranger = new List<ThoughtDef>() };
            for (int i = 0; i < madeMoodN; i++) if (moodKind[i] == 0 || has != null && has.Contains(madeMood[i])) l.mood.Add(madeMood[i]);
            for (int i = 0; i < madeSocialN; i++) { var d = madeSocial[i]; if (socialKind[i] == 1 && (has == null || !has.Contains(d))) continue; l.known.Add(d); if (socialKind[i] != 2) l.stranger.Add(d); }
            return l;
        }
        static Lists Of(Ideo ideo) { if (ideo == null) return godless ??= Make(null); if (lists.TryGetValue(ideo, out var l)) return l; l = Make(ideo); lists.AddOrUpdate(ideo, l); return l; }

        static List<ThoughtDef> Mood(SituationalThoughtHandler h)
        {
            var all = ThoughtUtility.situationalNonSocialThoughtDefs; if (off || !MapWork.Has(MapWork.Beliefs) || !Crowd.OnMain || !Ready()) return all; var l = Of(h.pawn.Ideo).mood; moods++; moodsLeftOut += all.Count - l.Count;
            if ((moods & 2047) == 1 || Every) Check(h, null, all, l); return l;
        }
        static List<ThoughtDef> Social(SituationalThoughtHandler h, Pawn other)
        {
            var all = ThoughtUtility.situationalSocialThoughtDefs; if (off || !MapWork.Has(MapWork.Beliefs) || !Crowd.OnMain || !Ready()) return all; var o = Of(h.pawn.Ideo); opinions++; var l = o.known; if (!RelationsUtility.PawnsKnowEachOther(h.pawn, other)) { l = o.stranger; strangers++; } opinionsLeftOut += all.Count - l.Count;
            if ((opinions & 2047) == 1 || Every) Check(h, other, all, l); return l;
        }
        // now and then the kinds that were left out are tried in the game's own way as well: each has to come to nothing
        static void Check(SituationalThoughtHandler h, Pawn other, List<ThoughtDef> all, List<ThoughtDef> kept)
        {
            int k = 0; foreach (var d in all)
            {
                if (k < kept.Count && ReferenceEquals(kept[k], d)) { k++; continue; } compared++; Thought t = other == null ? tryMood(h, d) : tryOther(h, d, other); if (t == null) continue;
                wrong++; off = true; if (firstWrong == "") firstWrong = d.defName + " of " + h.pawn + (other == null ? "" : " about " + other); Log.Warning("[Gone to Plaid] Shorter lists of thoughts switched off for this session: " + firstWrong); return;
            }
            if (k != kept.Count) { wrong++; off = true; firstWrong = "the order of the kinds"; }
        }

        [HarmonyPatch(typeof(SituationalThoughtHandler), "UpdateAllMoodThoughts")]
        static class Patch_Mood
        {
            static bool Prepare() => PlaidMod.Settings.speedBeliefs;
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code) => Swap(code, nameof(ThoughtUtility.situationalNonSocialThoughtDefs), nameof(Mood), false);
        }
        [HarmonyPatch(typeof(SituationalThoughtHandler), "CheckRecalculateSocialThoughts")]
        static class Patch_Social
        {
            static bool Prepare() => PlaidMod.Settings.speedBeliefs;
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code) => Swap(code, nameof(ThoughtUtility.situationalSocialThoughtDefs), nameof(Social), true);
        }
        static IEnumerable<CodeInstruction> Swap(IEnumerable<CodeInstruction> code, string field, string to, bool two)
        {
            var f = AccessTools.Field(typeof(ThoughtUtility), field); int n = 0; var r = new List<CodeInstruction>();
            foreach (var c in code) { if (!c.LoadsField(f)) { r.Add(c); continue; } n++; r.Add(new CodeInstruction(OpCodes.Ldarg_0) { labels = c.labels, blocks = c.blocks }); if (two) r.Add(new CodeInstruction(OpCodes.Ldarg_1)); r.Add(new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(BeliefThoughts), to))); }
            if (n != 1) throw new Exception("SituationalThoughtHandler looks different than expected (" + field + " " + n + " times)"); return r;
        }
        [HarmonyPatch(typeof(Ideo), "RecachePossibleSituationalThoughts")]
        static class Patch_Beliefs { static bool Prepare() => PlaidMod.Settings.speedBeliefs; static void Postfix(Ideo __instance) => lists.Remove(__instance); }

        public static void Zero() { moods = moodsLeftOut = opinions = strangers = opinionsLeftOut = compared = wrong = 0; }
        public static string Report() => $"thoughts: moods {moods:N0}, {moodsLeftOut / (double)Math.Max(1, moods):0.0} of {madeMoodN} kinds left out each; opinions {opinions:N0} ({strangers:N0} of strangers), {opinionsLeftOut / (double)Math.Max(1, opinions):0.0} of {madeSocialN} kinds left out each; compared {compared:N0}, wrong {wrong}" + (firstWrong == "" ? "" : " (first: " + firstWrong + ")");
    }

    // ------------------------------------------------------------------------------------------------------------------------------
    // "Is an enemy near?" (rescuing, fleeing): the game first writes down everybody on the map who is hostile, then looks for one who is near enough.
    // Here the distance comes first, and nothing is written down. Asked in the same order, so the same enemy is found.
    public static class EnemyNear
    {
        public static long asked, near, compared, wrong; public static string firstWrong = ""; static bool off; public static bool Every;
        static bool Near(Pawn p, IntVec3 at, IAttackTarget t, float radius, bool fog, bool melee, bool los)
        {
            if (!at.InHorDistOf(((Thing)t).Position, radius)) return false; near++; var th = t.Thing; if (!GenHostility.HostileTo((Thing)p, th) || t.ThreatDisabled(p)) return false; if (!fog && th.Position.Fogged(th.Map)) return false;
            if (los && !GenSight.LineOfSightToThing(at, th, p.MapHeld, false, null)) return false;
            if (melee && t is Pawn o && o.equipment != null) { var eq = o.equipment.PrimaryEq; if (eq != null && !eq.PrimaryVerb.IsMeleeAttack) return false; } return true;
        }
        [HarmonyPatch(typeof(GenAI), nameof(GenAI.EnemyIsNear), new[] { typeof(Pawn), typeof(float), typeof(Thing), typeof(bool), typeof(bool) }, new[] { ArgumentType.Normal, ArgumentType.Normal, ArgumentType.Out, ArgumentType.Normal, ArgumentType.Normal })]
        static class Patch_Near
        {
            static bool Prepare() => PlaidMod.Settings.speedEnemyNear;
            static bool Prefix(Pawn p, float radius, ref Thing threat, bool meleeOnly, bool requireLos, ref bool __result, out Thing __state, bool __runOriginal)
            {
                __state = null; if (off || !MapWork.Has(MapWork.Enemy) || !__runOriginal || p == null || !Crowd.OnMain || !p.Spawned) return __runOriginal; var cache = p.Map.attackTargetsCache; var at = p.Position; bool fog = at.Fogged(p.Map); IAttackTarget found = null; asked++;
                var f = p.Faction; if (f != null) foreach (var t in cache.TargetsHostileToFaction(f)) if (Near(p, at, t, radius, fog, meleeOnly, requireLos)) { found = t; break; }
                if (found == null) foreach (var t in cache.pawnsInAggroMentalState) if (Near(p, at, t, radius, fog, meleeOnly, requireLos)) { found = t; break; }
                if (found == null) foreach (var t in cache.factionlessHumanlikes) if (Near(p, at, t, radius, fog, meleeOnly, requireLos)) { found = t; break; }
                if (found == null && (PrisonBreakUtility.IsPrisonBreaking(p) || ModsConfig.IdeologyActive && SlaveRebellionUtility.IsRebelling(p))) return true;   // (the few that also look at their own side: the game's way)
                if ((asked & 255) == 1 || Every) { __state = found == null ? p : (Thing)found; return true; }
                threat = (Thing)found; __result = found != null; return false;
            }
            static void Postfix(Pawn p, ref Thing threat, bool __result, Thing __state)
            {
                if (__state == null) return; compared++; var mine = ReferenceEquals(__state, p) ? null : __state; if (ReferenceEquals(mine, threat) && __result == (mine != null)) return;
                wrong++; off = true; if (firstWrong == "") firstWrong = $"{p}: the game {threat?.ToString() ?? "nobody"}, here {mine?.ToString() ?? "nobody"}"; Log.Warning("[Gone to Plaid] Enemies nearby, distance first: switched off for this session: " + firstWrong);
            }
        }
        public static void Zero() { asked = near = compared = wrong = 0; }
        public static string Report() => $"is an enemy near: asked {asked:N0}, {near / (double)Math.Max(1, asked):0.0} in reach each; compared {compared:N0}, wrong {wrong}" + (firstWrong == "" ? "" : " (first: " + firstWrong + ")");
    }

    // ------------------------------------------------------------------------------------------------------------------------------
    // When somebody dies the game goes through everybody alive, in the world too, to find animals whose master he was. For that it puts the list of all
    // of them together again, each time. Here it is known who has ever been anybody's master; for the others the walk is left out.
    public static class MastersKnown
    {
        static readonly HashSet<Pawn> masters = new HashSet<Pawn>(); static readonly System.WeakReference<Game> game = new System.WeakReference<Game>(null); static readonly List<Pawn> nobody = new List<Pawn>(); public static long asked, walked, compared, wrong; static bool off;
        static void Add(Pawn p) { if (p != null) lock (masters) masters.Add(p); }
        static bool Known(Pawn p) { lock (masters) return masters.Contains(p); }
        static List<Pawn> WhoCouldObey(Pawn dead)
        {
            asked++; var g = Current.Game; if (g == null || !Crowd.OnMain || !MapWork.Has(MapWork.Deaths)) return PawnsFinder.AllMapsWorldAndTemporary_Alive;
            if (!game.TryGetTarget(out var was) || !ReferenceEquals(was, g)) { game.SetTarget(g); var all = PawnsFinder.AllMapsWorldAndTemporary_Alive; for (int i = 0; i < all.Count; i++) Add(all[i].playerSettings?.master); }
            if (off || Known(dead)) { walked++; return PawnsFinder.AllMapsWorldAndTemporary_Alive; }
            if ((asked & 31) == 1) { compared++; var all = PawnsFinder.AllMapsWorldAndTemporary_Alive; for (int i = 0; i < all.Count; i++) if (ReferenceEquals(all[i].playerSettings?.master, dead)) { wrong++; off = true; Log.Warning("[Gone to Plaid] " + dead + " had an animal nobody knew of; looked for everybody's again from now on"); return all; } }
            return nobody;
        }
        [HarmonyPatch(typeof(Pawn), nameof(Pawn.Destroy))]
        static class Patch_Destroy
        {
            static bool Prepare() => PlaidMod.Settings.speedDeaths;
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code) => Crowd.Replace(code, "Pawn.Destroy", (AccessTools.PropertyGetter(typeof(PawnsFinder), nameof(PawnsFinder.AllMapsWorldAndTemporary_Alive)), new[] { new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(MastersKnown), nameof(WhoCouldObey))) }));
        }
        [HarmonyPatch(typeof(Pawn_PlayerSettings), nameof(Pawn_PlayerSettings.Master), MethodType.Setter)]
        static class Patch_Master { static void Postfix(Pawn_PlayerSettings __instance) => Add(__instance.master); }
        [HarmonyPatch(typeof(Pawn_PlayerSettings), nameof(Pawn_PlayerSettings.ExposeData))]
        static class Patch_Load { static void Postfix(Pawn_PlayerSettings __instance) { if (Scribe.mode == LoadSaveMode.PostLoadInit) Add(__instance.master); } }
        [HarmonyPatch(typeof(MemoryUtility), nameof(MemoryUtility.ClearAllMapsAndWorld))]
        static class Patch_GameEnds { static void Prefix() { lock (masters) masters.Clear(); game.SetTarget(null); } }
        public static void Zero() { asked = walked = compared = wrong = 0; }
        public static string Report() => $"masters of animals: {masters.Count} known, asked {asked:N0} times, looked for {walked:N0} times; compared {compared:N0}, wrong {wrong}";
    }
}
