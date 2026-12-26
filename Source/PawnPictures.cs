using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using Unity.Jobs;
using Verse;
using Verse.AI;

namespace GoneToPlaid
{
    // Pictures of people that are painted once and shown again: portraits, and the ones used when zoomed out. The game throws them away whenever
    // somebody starts a job and whenever anything in his health changes, although he mostly looks just as before. Here it is written down how he
    // looked when they were painted (standing or lying, up or down, dead, with a head, every wound and part that shows), and at those two
    // places a picture is only thrown away if that is different now, or a minute old. Everything else that changes a look (clothes, hair, genes,
    // lying down in a bed) tells the game itself and works as before.
    public static class PawnPictures
    {
        const int Old = 60000;
        sealed class Look { public ulong portrait, atlas; public bool portraitKnown, atlasKnown, portraitMixed, atlasMixed; public int portraitAt, atlasAt; }
        static readonly ConditionalWeakTable<Pawn, Look> looks = new ConditionalWeakTable<Pawn, Look>();
        public static long asked, kept, atlasAsked, atlasKept, painted;
        public static void Zero() { asked = kept = atlasAsked = atlasKept = painted = 0; }
        static bool On => MapWork.Has(MapWork.Portraits) && Crowd.OnMain;

        // how somebody looks, as far as a picture shows it
        internal static ulong Key(Pawn p)
        {
            ulong h = 14695981039346656037UL; void Mix(ulong v) => h = (h ^ v) * 1099511628211UL; var health = p.health; var set = health?.hediffSet;
            Mix((ulong)p.GetPosture()); Mix((p.Dead ? 1UL : 0) | (p.Downed ? 2UL : 0) | (p.Spawned ? 4UL : 0) | ((ulong)(health?.State ?? 0) << 4)); Mix((ulong)(p.ageTracker?.CurLifeStageIndex ?? 0)); Mix((ulong)(p.CurJobDef?.shortHash == JobDefOf.LayDown.shortHash ? 1 : 0));
            if (set != null)
            {
                Mix(set.HasHead ? 1UL : 0); var l = set.hediffs;
                for (int i = 0; i < l.Count; i++) { var d = l[i]; Mix((uint)d.loadID | (ulong)d.def.shortHash << 32 | (d.Visible ? 1UL << 48 : 0) | (d.IsPermanent() ? 1UL << 49 : 0) | (d.IsTended() ? 1UL << 50 : 0) | (ulong)(d.CurStageIndex & 255) << 51); if (d.Part != null) Mix((ulong)d.Part.Index + 1); }
            }
            return h;
        }
        static bool Same(Look l, bool portrait, ulong key) => portrait ? !l.portraitMixed && l.portrait == key && Environment.TickCount - l.portraitAt < Old : !l.atlasMixed && l.atlas == key && Environment.TickCount - l.atlasAt < Old;

        // (called instead of the game's own "throw the portraits away")
        internal static void PortraitMaybe(Pawn p)
        {
            if (On && p != null && looks.TryGetValue(p, out var l) && l.portraitKnown)
            {
                asked++; if (Same(l, true, Key(p))) { kept++; return; } l.portraitKnown = l.portraitMixed = false;
            }
            PortraitsCache.SetDirty(p);
        }
        internal static bool AtlasMaybe(Pawn p)
        {
            if (On && p != null && looks.TryGetValue(p, out var l) && l.atlasKnown)
            {
                atlasAsked++; if (Same(l, false, Key(p))) { atlasKept++; return false; } l.atlasKnown = l.atlasMixed = false;
            }
            return GlobalTextureAtlasManager.TryMarkPawnFrameSetDirty(p);
        }
        static readonly MethodInfo setDirty = AccessTools.Method(typeof(PortraitsCache), nameof(PortraitsCache.SetDirty)), mark = AccessTools.Method(typeof(GlobalTextureAtlasManager), nameof(GlobalTextureAtlasManager.TryMarkPawnFrameSetDirty));
        static CodeInstruction[] To(string n) => new[] { new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(PawnPictures), n)) };

        [HarmonyPatch(typeof(JobDriver), nameof(JobDriver.SetInitialPosture))]
        static class Patch_Job
        {
            static bool Prepare() => PlaidMod.Settings.speedPortraits;
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code) => Crowd.Replace(code, "a job's first posture", (setDirty, To(nameof(PortraitMaybe))));
        }
        [HarmonyPatch(typeof(HediffSet), nameof(HediffSet.DirtyCache))]
        static class Patch_Health
        {
            static bool Prepare() => PlaidMod.Settings.speedPortraits;
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code) => Crowd.Replace(code, "a change in somebody's health", (setDirty, To(nameof(PortraitMaybe))), (mark, To(nameof(AtlasMaybe))));
        }
        // a picture is painted: that's how he looks. If another of his pictures shows him differently, the next question throws all of them away
        [HarmonyPatch(typeof(PawnCacheRenderer), nameof(PawnCacheRenderer.RenderPawn))]
        static class Patch_Paint
        {
            static bool Prepare() => PlaidMod.Settings.speedPortraits;
            static void Postfix(Pawn pawn, bool portrait)
            {
                if (pawn == null || !On) return; painted++; var l = looks.GetValue(pawn, _ => new Look()); ulong key = Key(pawn);
                if (portrait) { if (!l.portraitKnown) { l.portraitKnown = true; l.portraitMixed = false; l.portrait = key; l.portraitAt = Environment.TickCount; } else if (l.portrait != key) l.portraitMixed = true; }
                else { if (!l.atlasKnown) { l.atlasKnown = true; l.atlasMixed = false; l.atlas = key; l.atlasAt = Environment.TickCount; } else if (l.atlas != key) l.atlasMixed = true; }
            }
        }
        public static string Report() => $"pictures of people: painted {painted:N0}; portraits to be thrown away {asked:N0} times, he still looked the same {kept:N0} times; zoomed-out pictures {atlasAsked:N0} / {atlasKept:N0}";
    }

    // Drawing pawns: before each picture the game works out where everybody in the view stands between two tiles, and for that goes through
    // everything on the nine and more tiles around him, looking for other people he would stand on. Here the tiles that hold a pawn at all are
    // marked once per picture, in one pass over the pawns, and tiles without one are passed over.
    //  - And the small job that sorts out what can't be seen is done at once instead of being handed to other threads when it is short: waking
    //    them takes longer than the job itself.
    public static class PawnTiles
    {
        static ulong[] marks = Array.Empty<ulong>(); static readonly List<int> set = new List<int>(); static Map map; static int width, height; static bool on; public static bool Check; public static long compared, wrong; public static long times, people, inline, jobs; static string firstWrong = "";
        public static void Zero() { firstWrong = ""; times = people = inline = jobs = compared = wrong = 0; }
        static void Begin(Map m)
        {
            on = false; if (m == null || !MapWork.Has(MapWork.Turning) || !Crowd.OnMain || PeopleAround.Usable()) return; foreach (int i in set) marks[i] = 0; set.Clear(); map = m; width = m.Size.x; height = m.Size.z; int n = (width * height >> 6) + 1; if (marks.Length < n) marks = new ulong[n];
            var l = m.listerThings.ThingsInGroup(ThingRequestGroup.Pawn); times++; people += l.Count;      // not the game's list of pawns on the map: that one leaves out those asleep until something wakes them, and they stand on a tile too
            for (int i = 0; i < l.Count; i++) { var p = l[i]; if (p.def.size.x == 1 && p.def.size.z == 1) Mark(p.Position); else foreach (var c in p.OccupiedRect().ExpandedBy(Math.Max(p.def.size.x, p.def.size.z))) Mark(c); }      // as the game enters them in its grid; a big one takes up other tiles as soon as it turns, and turning is what goes on here, so every tile it could then stand on is marked (the game looks for itself there)
            on = true;
        }
        static void Mark(IntVec3 c) { if ((uint)c.x >= (uint)width || (uint)c.z >= (uint)height) return; int at = c.z * width + c.x; ref ulong w = ref marks[at >> 6]; if (w == 0) set.Add(at >> 6); w |= 1UL << (at & 63); }
        static void End() => on = false;
        // in the map, and somebody there?
        internal static bool Somebody(IntVec3 c, Map m)
        {
            if (!on || !ReferenceEquals(m, map)) return c.InBounds(m); if ((uint)c.x >= (uint)width || (uint)c.z >= (uint)height) return false; int at = c.z * width + c.x; bool there = (marks[at >> 6] >> (at & 63) & 1) != 0; if (Check && !there && Crowd.OnMain) { compared++; var l = c.GetThingList(m); for (int i = 0; i < l.Count; i++) if (l[i] is Pawn q) { if (wrong++ == 0) firstWrong = $", first {q} ({q.def.defName}, {q.def.size.x} x {q.def.size.z}, turned {q.Rotation}) at {q.Position}, asked for {c}"; return true; } } return there;
        }
        [HarmonyPatch]
        static class Patch_Around
        {
            static bool Prepare() => PlaidMod.Settings.speedTurning;
            static IEnumerable<MethodBase> TargetMethods() { yield return AccessTools.Method(typeof(PawnCollisionTweenerUtility), "GetPawnsStandingAtOrAboutToStandAt"); yield return AccessTools.Method(typeof(PawnCollisionTweenerUtility), "CanGoDirectlyToNextCell"); }
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code) => Crowd.Replace(code, "people around a pawn", (AccessTools.Method(typeof(GenGrid), nameof(GenGrid.InBounds), new[] { typeof(IntVec3), typeof(Map) }), new[] { new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(PawnTiles), nameof(Somebody))) }));
        }
        // the two times nobody moves: after the ticks, and while things are drawn
        [HarmonyPatch(typeof(PostTickVisuals), nameof(PostTickVisuals.ProcessPostTickVisuals))]
        static class Patch_After { static bool Prepare() => PlaidMod.Settings.speedTurning; static void Prefix(Map ___map) => Begin(___map); static void Finalizer() => End(); }
        [HarmonyPatch(typeof(DynamicDrawManager), nameof(DynamicDrawManager.DrawDynamicThings))]
        static class Patch_Draw { static bool Prepare() => PlaidMod.Settings.speedTurning; static void Prefix(Map ___map) => Begin(___map); static void Finalizer() => End(); }

        const int Short = 6000;
        static JobHandle Now<T>(T job, int count, int unit, JobHandle after) where T : struct, IJobParallelFor
        {
            if (count > Short || !MapWork.Has(MapWork.Turning)) { jobs++; return job.Schedule(count, unit, after); }
            after.Complete(); for (int i = 0; i < count; i++) job.Execute(i); inline++; return default;
        }
        [HarmonyPatch(typeof(DynamicDrawManager), "ComputeCulledThings")]
        static class Patch_Sort
        {
            static bool Prepare() => PlaidMod.Settings.speedTurning;
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
            {
                var l = new List<CodeInstruction>(code); int at = l.FindIndex(c => c.operand is MethodInfo m && m.Name == "Schedule" && m.DeclaringType == typeof(IJobParallelForExtensions) && m.IsGenericMethod), n = 0; foreach (var c in l) if (c.operand is MethodInfo m && m.Name == "Schedule") n++;
                var now = AccessTools.Method(typeof(PawnTiles), nameof(Now)); if (at < 0 || n != 1) throw new Exception("sorting out what can't be seen looks different than expected"); var was = (MethodInfo)l[at].operand; var mine = now.MakeGenericMethod(was.GetGenericArguments());
                var a = was.GetParameters(); var b = mine.GetParameters(); bool same = a.Length == b.Length && was.ReturnType == mine.ReturnType; for (int i = 0; same && i < a.Length; i++) same = a[i].ParameterType == b[i].ParameterType; if (!same) throw new Exception("sorting out what can't be seen is asked differently than expected");
                l[at] = new CodeInstruction(OpCodes.Call, mine) { labels = l[at].labels, blocks = l[at].blocks }; return l;
            }
        }
        public static string Report() => $"pawns between tiles: tiles with somebody marked {times:N0} times, {(times == 0 ? 0 : people / times):N0} people each; what can't be seen sorted out at once {inline:N0} times, by other threads {jobs:N0} times" + (compared > 0 ? $"; compared {compared:N0}, wrong {wrong}{firstWrong}" : "");
    }
}
