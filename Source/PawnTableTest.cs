using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;

namespace GoneToPlaid.Benchmark
{
    // The game's own pawns against a table of them, in the running game. With a table, the game's "doors" to a pawn's
    // food, rest, mood and drafted are translated: whenever anyone asks (the game or another mod) the table is asked too and
    // its answer compared, but the pawn's own value is what they get: the table runs on the side and can't change the game. Commands and
    // effects are given to single pawns all the while, the same ones at the same tick in every run, and the same questions
    // asked every tick ("who is hungry", ...). Used by the benchmark only; the patches are taken out after each run.
    public static class PawnTableTest
    {
        const string Id = "wevegone.toplaid.pawntable";
        public const int Ticks = 27000;             // about five minutes at 350 colonists
        const int Questions = 7;
        static readonly string[] asked = { "food under 0.30", "rest under 0.30", "health under 100%", "drafted", "downed", "doing one job", "20 pawns' 3 needs" };
        static readonly string[] factNames = { "food", "rest", "mood", "health", "job", "drafted", "downed" };
        public static bool Active; static int kind; static Map map; static int startTick;
        static PawnStore store; static int[] rowOf = Array.Empty<int>(); static Pawn[] pawnAt; static int rows; static readonly Stack<int> free = new Stack<int>();
        static bool[] healthDirty; static readonly List<int> dirty = new List<int>(); static int[] found; static int jobCount; static bool busy;
        static readonly AccessTools.FieldRef<Need, float> levelOf = AccessTools.FieldRefAccess<Need, float>("curLevelInt");
        static readonly AccessTools.FieldRef<Need, Pawn> pawnOf = AccessTools.FieldRefAccess<Need, Pawn>("pawn");
        static readonly AccessTools.FieldRef<Pawn_DraftController, bool> draftedOf = AccessTools.FieldRefAccess<Pawn_DraftController, bool>("draftedInt");
        static readonly AccessTools.FieldRef<SummaryHealthHandler, Pawn> healthPawn = AccessTools.FieldRefAccess<SummaryHealthHandler, Pawn>("pawn");
        static readonly AccessTools.FieldRef<Pawn_JobTracker, Pawn> jobPawn = AccessTools.FieldRefAccess<Pawn_JobTracker, Pawn>("pawn");
        static readonly AccessTools.FieldRef<Pawn_HealthTracker, Pawn> trackerPawn = AccessTools.FieldRefAccess<Pawn_HealthTracker, Pawn>("pawn");
        static readonly long[] spent = new long[Questions], hits = new long[Questions]; static long asks;
        static long reads, writes, commands, commandsWrong, checks, wrongValues, wrongAnswers, answersChecked, tidySpent, allocated, commandErrors; static readonly long[] wrongBy = new long[PawnStore.F];
        static readonly Dictionary<string, int> given = new Dictionary<string, int>(); static string firstWrong = "", lastError = "", problem = "";
        static readonly List<(int tick, Pawn p)> undraft = new List<(int, Pawn)>();
        static JobDef[] jobsAsked; static string sizes = "";

        static int Kind(Need n) => n is Need_Food ? 0 : n is Need_Rest ? 1 : n is Need_Mood ? 2 : -1;
        static int Row(Pawn p) { if (p == null) return -1; int id = p.thingIDNumber; return (uint)id < (uint)rowOf.Length ? rowOf[id] - 1 : -1; }

        public static void Begin(Map m, int which)
        {
            End();
            kind = which - 1; map = m; startTick = Find.TickManager.TicksGame; problem = firstWrong = lastError = "";
            Array.Clear(spent, 0, Questions); Array.Clear(hits, 0, Questions); Array.Clear(wrongBy, 0, wrongBy.Length);
            asks = reads = writes = commands = commandsWrong = checks = wrongValues = wrongAnswers = answersChecked = tidySpent = commandErrors = wrongReads = looks = recorded = 0; askers.Clear(); given.Clear(); undraft.Clear();
            jobCount = DefDatabase<JobDef>.AllDefsListForReading.Max(d => d.index) + 1; found = new int[65536];
            jobsAsked = new[] { JobDefOf.Goto, JobDefOf.DoBill, JobDefOf.HaulToCell, JobDefOf.Ingest, JobDefOf.LayDown, JobDefOf.FinishFrame, JobDefOf.Sow, JobDefOf.Wait_Wander };
            PawnTableLog.Open("version " + kind + ", " + PawnStore.Name(kind) + ", " + m.mapPawns.AllPawnsSpawnedCount + " pawns, tick " + startTick);
            sizes = PawnSizes(m); PawnTableLog.Line(sizes);
            var h = new Harmony(Id);
            h.Patch(AccessTools.Method(typeof(TickManager), nameof(TickManager.DoSingleTick)), prefix: new HarmonyMethod(typeof(PawnTableTest), nameof(EachTick)) { priority = Priority.First });
            if (kind > 0)
            {
                long a = GC.GetAllocatedBytesForCurrentThread();
                int cap = Math.Min(65000, m.mapPawns.AllPawnsSpawnedCount * 2 + 512);
                store = PawnStore.Make(kind, cap, jobCount); pawnAt = new Pawn[cap]; healthDirty = new bool[cap]; rowOf = new int[1 << 21]; rows = 0; free.Clear(); dirty.Clear();
                foreach (var p in m.mapPawns.AllPawnsSpawned.ToList()) Add(p);
                PawnTableLog.Line("table filled, " + rows + " rows"); store.Tidy(); allocated = GC.GetAllocatedBytesForCurrentThread() - a;
                Hooks(h); PawnTableLog.Line("translator in place" + (problem == "" ? "" : "; PROBLEM: " + problem));
            }
            Active = true;
        }

        static void Hooks(Harmony h)
        {
            HarmonyMethod M(string n) => new HarmonyMethod(typeof(PawnTableTest), n);
            h.Patch(AccessTools.PropertySetter(typeof(Need), nameof(Need.CurLevel)), transpiler: M(nameof(StoreInTable)));
            h.Patch(AccessTools.PropertyGetter(typeof(Need), nameof(Need.CurLevel)), transpiler: M(nameof(ReadFromTable)));
            h.Patch(AccessTools.PropertySetter(typeof(Pawn_DraftController), nameof(Pawn_DraftController.Drafted)), transpiler: M(nameof(StoreInTable)));
            h.Patch(AccessTools.PropertyGetter(typeof(Pawn_DraftController), nameof(Pawn_DraftController.Drafted)), transpiler: M(nameof(ReadFromTable)));
            h.Patch(AccessTools.Method(typeof(SummaryHealthHandler), nameof(SummaryHealthHandler.Notify_HealthChanged)), postfix: M(nameof(HealthChanged)));
            foreach (var n in new[] { "StartJob", "CleanupCurrentJob" }) h.Patch(AccessTools.Method(typeof(Pawn_JobTracker), n), postfix: M(nameof(JobChanged)));
            foreach (var n in new[] { "MakeDowned", "MakeUndowned" }) h.Patch(AccessTools.Method(typeof(Pawn_HealthTracker), n), postfix: M(nameof(DownedChanged)));
            h.Patch(AccessTools.Method(typeof(Pawn), nameof(Pawn.SpawnSetup)), postfix: M(nameof(Spawned)));
            h.Patch(AccessTools.Method(typeof(Pawn), nameof(Pawn.DeSpawn)), prefix: M(nameof(Gone)));
        }

        public static void End()
        {
            if (map == null) return;
            Active = false; PawnTableLog.Line("taking the translator out");
            try { new Harmony(Id).UnpatchAll(Id); } catch (Exception e) { Log.Error("[Gone to Plaid] pawn table: " + e.Message); }
            store = null; pawnAt = null; rowOf = Array.Empty<int>(); map = null; dirty.Clear(); undraft.Clear(); found = null; PawnTableLog.Close(problem == "" ? "normal" : problem);
        }

        // the pawns' own fields are always written too, so the game can go on without the table
        static void Fail(string where, Exception e)
        {
            Active = false; if (problem == "") problem = where + ": " + e.GetType().Name + ": " + e.Message;
            PawnTableLog.Line("TABLE FAILED in " + where + ", the game goes on with the pawns' own values: " + e);
            Log.Error("[Gone to Plaid] pawn table, " + where + ": " + e);
        }

        // ---------------- the translator ----------------
        static IEnumerable<CodeInstruction> StoreInTable(IEnumerable<CodeInstruction> code)
        {
            var lv = AccessTools.Field(typeof(Need), "curLevelInt"); var dr = AccessTools.Field(typeof(Pawn_DraftController), "draftedInt"); int n = 0;
            foreach (var c in code)
            {
                if (c.opcode == OpCodes.Stfld && (Equals(c.operand, lv) || Equals(c.operand, dr))) { c.opcode = OpCodes.Call; c.operand = AccessTools.Method(typeof(PawnTableTest), Equals(c.operand, lv) ? nameof(SetLevel) : nameof(SetDrafted)); n++; }
                yield return c;
            }
            if (n != 1) problem = "a door for writing looks different";
        }
        static IEnumerable<CodeInstruction> ReadFromTable(IEnumerable<CodeInstruction> code)
        {
            var lv = AccessTools.Field(typeof(Need), "curLevelInt"); var dr = AccessTools.Field(typeof(Pawn_DraftController), "draftedInt"); int n = 0;
            foreach (var c in code)
            {
                if (c.opcode == OpCodes.Ldfld && (Equals(c.operand, lv) || Equals(c.operand, dr))) { c.opcode = OpCodes.Call; c.operand = AccessTools.Method(typeof(PawnTableTest), Equals(c.operand, lv) ? nameof(GetLevel) : nameof(GetDrafted)); n++; }
                yield return c;
            }
            if (n != 1) problem = "a door for reading looks different";
        }
        static void SetLevel(Need n, float v)
        {
            levelOf(n) = v; if (!Active) return;
            int f = Kind(n); if (f < 0) return; int r = Row(pawnOf(n));
            if (r >= 0) try { writes++; store.Set(f, r, PawnStore.Group(v), v); } catch (Exception e) { Fail("writing a need", e); }
        }
        static float GetLevel(Need n)
        {
            if (!Active || !UnityData.IsInMainThread) return levelOf(n);
            int f = Kind(n); if (f < 0) return levelOf(n); int r = Row(pawnOf(n));
            if (r < 0) return levelOf(n);
            try { if (store.Get(f, r) == PawnStore.None) return levelOf(n); reads++; float v = store.Level(f, r); if (v != levelOf(n)) WrongRead("pawn number " + pawnOf(n).thingIDNumber + ", need " + f + ": table " + v.ToString("R") + ", pawn " + levelOf(n).ToString("R")); if (reads % 997 == 0) Who(); return levelOf(n); } catch (Exception e) { Fail("reading a need", e); return levelOf(n); }
        }
        // every answer given to a method of the game is compared with the pawn's own value; and now and then, who asked
        static long recorded;
        static void Wrong(string kindOf, string data)
        {
            if (firstWrong == "") firstWrong = kindOf + ": " + data.Split('\n')[0];
            if (++recorded <= 20000) PawnTableLog.Line("WRONG " + kindOf + ", tick " + (Current.Game == null ? 0 : Find.TickManager.TicksGame - startTick) + ": " + data);
            else if (recorded == 20001) PawnTableLog.Line("20,000 wrong ones recorded; the rest are only counted");
        }
        static long wrongReads, looks; static readonly Dictionary<string, int> askers = new Dictionary<string, int>();
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static void WrongRead(string what)
        {
            Wrong("answer to a method", what + (++wrongReads <= 100 ? "; asked by\n" + new StackTrace(2, false) : ""));
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static void Who()
        {
            var st = new StackTrace(2, false); looks++;
            for (int i = 0; i < st.FrameCount; i++)
            {
                var m = st.GetFrame(i)?.GetMethod(); if (m == null) continue; string n = m.Name;
                if (n.Contains("CurLevel") || n.Contains("get_Drafted") || n == nameof(GetLevel) || n == nameof(GetDrafted)) continue;
                string k = (m.DeclaringType?.Name ?? "") + "." + n; askers.TryGetValue(k, out int c); askers[k] = c + 1; return;
            }
        }
        static void SetDrafted(Pawn_DraftController d, bool v) { draftedOf(d) = v; if (!Active) return; int r = Row(d.pawn); if (r >= 0) try { writes++; store.Set(5, r, (ushort)(v ? 1 : 0), 0); } catch (Exception e) { Fail("writing drafted", e); } }
        static bool GetDrafted(Pawn_DraftController d)
        {
            if (!Active || !UnityData.IsInMainThread) return draftedOf(d);
            int r = Row(d.pawn); if (r < 0) return draftedOf(d);
            try { reads++; bool v = store.Get(5, r) == 1; if (v != draftedOf(d)) WrongRead("pawn number " + d.pawn.thingIDNumber + ", drafted: table " + v + ", pawn " + draftedOf(d)); if (reads % 997 == 0) Who(); return draftedOf(d); } catch (Exception e) { Fail("reading drafted", e); return draftedOf(d); }
        }
        static void HealthChanged(SummaryHealthHandler __instance) { int r = Active ? Row(healthPawn(__instance)) : -1; if (r >= 0 && !healthDirty[r]) { healthDirty[r] = true; dirty.Add(r); } }
        static void JobChanged(Pawn_JobTracker __instance) { int r = Active ? Row(jobPawn(__instance)) : -1; if (r >= 0) try { writes++; store.Set(4, r, JobOf(jobPawn(__instance)), 0); } catch (Exception e) { Fail("a job change", e); } }
        static void DownedChanged(Pawn_HealthTracker __instance) { int r = Active ? Row(trackerPawn(__instance)) : -1; if (r >= 0) try { writes++; store.Set(6, r, (ushort)(__instance.Downed ? 1 : 0), 0); } catch (Exception e) { Fail("a pawn going down", e); } }
        static void Spawned(Pawn __instance) { if (!Active || !__instance.Spawned || __instance.Map != map) return; try { Add(__instance); PawnTableLog.Step("arrived: " + __instance); } catch (Exception e) { Fail("a pawn arriving", e); } }
        static void Gone(Pawn __instance)
        {
            int r = Active ? Row(__instance) : -1; if (r < 0) return;
            try {
            for (int f = 0; f < PawnStore.F; f++) store.Set(f, r, PawnStore.None, 0);
            rowOf[__instance.thingIDNumber] = 0; pawnAt[r] = null; free.Push(r); PawnTableLog.Step("left the map: " + __instance);
            } catch (Exception e) { Fail("a pawn leaving", e); }
        }
        static void Add(Pawn p)
        {
            if (Row(p) >= 0) return;
            int id = p.thingIDNumber; if (id < 0) return; if (id >= rowOf.Length) Array.Resize(ref rowOf, Math.Max(id + 1, rowOf.Length * 2));
            int r = free.Count > 0 ? free.Pop() : rows < pawnAt.Length ? rows++ : -1;
            if (r < 0) { problem = "more pawns than rows"; return; }
            pawnAt[r] = p; rowOf[id] = r + 1;
            for (int f = 0; f < PawnStore.F; f++) { ushort g = Real(p, f, out float v); store.Set(f, r, g, v); }
        }
        static void Flush()
        {
            for (int i = 0; i < dirty.Count; i++) { int r = dirty[i]; healthDirty[r] = false; var p = pawnAt[r]; if (p != null) store.Set(3, r, Real(p, 3, out _), 0); }
            dirty.Clear();
        }

        // ---------------- the pawn itself ----------------
        static ushort JobOf(Pawn p) => p.jobs?.curJob?.def is JobDef d ? d.index : (ushort)0xFFFF;
        static Need NeedOf(Pawn p, int f) { var n = p.needs; return n == null ? null : f == 0 ? n.food : f == 1 ? (Need)n.rest : n.mood; }
        static ushort Real(Pawn p, int f, out float exact)
        {
            exact = 0;
            switch (f)
            {
                case 0: case 1: case 2: { var n = NeedOf(p, f); if (n == null) return PawnStore.None; exact = PawnWatch.TreeOnly ? n.CurLevel : levelOf(n); return PawnStore.Group(exact); }
                case 3: return (ushort)Mathf.Clamp((int)(p.health.summaryHealth.SummaryHealthPercent * 100f), 0, 100);
                case 4: return JobOf(p);
                case 5: return (ushort)(p.drafter != null && (PawnWatch.TreeOnly ? p.drafter.Drafted : draftedOf(p.drafter)) ? 1 : 0);
                default: return (ushort)(p.health.Downed ? 1 : 0);
            }
        }

        static void Range(int q, int now, out int f, out int lo, out int hi)
        {
            f = q <= 1 ? q : q == 2 ? 3 : q == 3 ? 5 : q == 4 ? 6 : 4; lo = q == 3 || q == 4 ? 1 : 0; hi = q <= 1 ? 29 : q == 2 ? 99 : 1;
            if (q == 5) lo = hi = jobsAsked[now % jobsAsked.Length].index;
        }
        static int AskPawns(int f, int lo, int hi, out long sum)
        {
            int n = 0; sum = 0; var l = map.mapPawns.AllPawnsSpawned;
            for (int i = 0; i < l.Count; i++) { var p = l[i]; int g = Real(p, f, out _); if (g >= lo && g <= hi) { n++; sum += p.thingIDNumber * 2654435761L; } }
            return n;
        }
        static int AskTable(int f, int lo, int hi, out long sum)
        {
            int n = store.Find(f, lo, hi, rows, found); sum = 0;
            for (int i = 0; i < n; i++) sum += pawnAt[found[i]].thingIDNumber * 2654435761L;
            return n;
        }

        static string Differ(int f, int lo, int hi)
        {
            var t = new HashSet<int>(); int n = store.Find(f, lo, hi, rows, found); for (int i = 0; i < n; i++) t.Add(pawnAt[found[i]].thingIDNumber);
            var p = new HashSet<int>(map.mapPawns.AllPawnsSpawned.Where(x => { int g = Real(x, f, out _); return g >= lo && g <= hi; }).Select(x => x.thingIDNumber));
            return $"table {t.Count}, pawns {p.Count}; only in the table: {string.Join(" ", t.Except(p).Take(50))}; missing from it: {string.Join(" ", p.Except(t).Take(50))}";
        }

        static double sink;
        static void EachTick()
        {
            if ((PawnEvents.Active || TileEvents.Active) && map != null && Find.CurrentMap != map && Find.Maps.Contains(map)) Current.Game.CurrentMap = map;      // (the events make other maps)
            if (!Active || busy || map == null || Find.CurrentMap != map) return;
            busy = true;
            try
            {
                int now = Find.TickManager.TicksGame - startTick; if (Trace > 0) { PawnTree.Rec = PawnTree.On && PawnTree.recRow.Length > 0 && PawnAccess.Now(now); if (PawnTree.Rec) PawnTree.recTicks++; PawnTree.Count = PawnTree.Rec || now % 97 == 0; if (PawnFast.On) { PawnFast.Rec = PawnFast.recRow.Length > 0 && PawnAccess.Now(now); if (PawnFast.Rec) PawnFast.recTicks++; PawnFast.Count = PawnFast.Rec || now % 97 == 0; } }
                Commands(now); PawnEvents.EachTick(now); TileEvents.EachTick(now);
                if (store != null) Flush();
                if (Trace == 0) for (int q = 0; q < 6; q++)      // (not when methods are being compared: the test's own questions would be among them)
                {
                    Range(q, now, out int f, out int lo, out int hi); long t = Stopwatch.GetTimestamp(); long sum;
                    int n = store == null ? AskPawns(f, lo, hi, out sum) : AskTable(f, lo, hi, out sum);
                    spent[q] += Stopwatch.GetTimestamp() - t; hits[q] += n;
                    if (store != null && now % 250 == 0) { int r = AskPawns(f, lo, hi, out long real); answersChecked++; if (r != n || real != sum) { wrongAnswers++; Wrong("search", asked[q] + ": " + Differ(f, lo, hi)); } }
                }
                if (Trace == 0)
                {
                    var l = map.mapPawns.AllPawnsSpawned; int c = l.Count; long t = Stopwatch.GetTimestamp();
                    for (int i = 0; i < 20; i++)
                    {
                        var p = l[(int)((now * 7919L + i * 104729L) % c)]; int r = store == null ? -1 : Row(p);
                        for (int f = 0; f < 3; f++) if (r >= 0) sink += store.Level(f, r); else { var nd = NeedOf(p, f); if (nd != null) sink += PawnWatch.TreeOnly ? nd.CurLevel : levelOf(nd); }
                    }
                    spent[6] += Stopwatch.GetTimestamp() - t;
                }
                if (now % 250 == 0) PawnStates.Check();
                if (Trace > 0 && now % 50 == 0) TraceOf(Trace).Add((now, Digest(), Summary()));
                asks++; if (now % 250 == 0) PawnTableLog.Step($"tick {now}: {map.mapPawns.AllPawnsSpawnedCount} pawns, {commands} commands, {commandsWrong} not arrived, {wrongValues} wrong facts, {wrongAnswers} wrong searches, {reads} answers to methods, {wrongReads} wrong, memory {GC.GetTotalMemory(false) >> 20} MB" + (firstWrong == "" ? "" : "; first wrong: " + firstWrong));
                if (store != null && now % 250 == 0) CheckAll(now);
                if (store != null && now % 60 == 0) { long t = Stopwatch.GetTimestamp(); store.Tidy(); tidySpent += Stopwatch.GetTimestamp() - t; }
            }
            catch (Exception e) { Fail("the test itself", e); }
            finally { busy = false; }
        }

        // every fact of every pawn, table against pawn; what differs is counted, then put right
        static void CheckAll(int now)
        {
            var l = map.mapPawns.AllPawnsSpawned;
            for (int i = 0; i < l.Count; i++)
            {
                var p = l[i]; int r = Row(p);
                if (r < 0) { wrongValues++; Wrong("fact", "pawn number " + p.thingIDNumber + " has no row"); Add(p); continue; }
                for (int f = 0; f < PawnStore.F; f++)
                {
                    ushort g = Real(p, f, out float v), have = store.Get(f, r); checks++;
                    if (have == g && (f >= PawnStore.Exact || g == PawnStore.None || store.Level(f, r) == v)) continue;
                    wrongValues++; wrongBy[f]++; Wrong("fact", $"pawn number {p.thingIDNumber} ({p.def.defName}), {factNames[f]}: table group {have}{(f < PawnStore.Exact ? " level " + store.Level(f, r).ToString("R") : "")}, pawn group {g}{(f < PawnStore.Exact ? " level " + v.ToString("R") : "")}");
                    store.Set(f, r, g, v);
                }
            }
        }

        // ---------------- commands and effects ----------------
        static void Commands(int now)
        {
            for (int i = undraft.Count - 1; i >= 0; i--) if (undraft[i].tick <= now) { var p = undraft[i].p; undraft.RemoveAt(i); if (p.Spawned && p.drafter != null && p.drafter.Drafted) { p.drafter.Drafted = false; Arrived(p, 5, "undraft"); } }
            if (now % 5 != 0) return;
            var list = map.mapPawns.FreeColonistsSpawned; int count = list.Count; if (count == 0) return;
            var rnd = new System.Random(now * 31 + 17);
            Pawn Pick() { int k = rnd.Next(count); return list.OrderBy(x => x.thingIDNumber).ElementAt(k); }
            try
            {
                int what = rnd.Next(100); var p = Pick(); PawnTableLog.Step($"tick {now}: about to give {p} command {what} (0-39 go, 40-54 draft, 55-69 food, 70-81 rest, 82-89 blood loss, 90-92 anesthetic, 93-99 25 tired)");
                if (what < 40)
                {
                    if (p.Downed) return;
                    if (CellFinder.TryRandomClosewalkCellNear(p.Position, map, 12, out var c)) { var j = JobMaker.MakeJob(JobDefOf.Goto, c); p.jobs.TryTakeOrderedJob(j, JobTag.Misc); Arrived(p, 4, "go there"); }
                }
                else if (what < 55) { if (p.Downed || p.drafter == null || p.drafter.Drafted) return; p.drafter.Drafted = true; undraft.Add((now + 500, p)); Arrived(p, 5, "draft"); }
                else if (what < 70) { if (p.needs?.food == null) return; p.needs.food.CurLevelPercentage = (float)rnd.NextDouble(); Arrived(p, 0, "food set"); }
                else if (what < 82) { if (p.needs?.rest == null) return; p.needs.rest.CurLevelPercentage = (float)rnd.NextDouble(); Arrived(p, 1, "rest set"); }
                else if (what < 90) { var hd = p.health.hediffSet.GetFirstHediffOfDef(HediffDefOf.BloodLoss); if (hd == null) { hd = HediffMaker.MakeHediff(HediffDefOf.BloodLoss, p); hd.Severity = 0.1f + 0.3f * (float)rnd.NextDouble(); p.health.AddHediff(hd); } else p.health.RemoveHediff(hd); Arrived(p, 3, "blood loss on or off"); }
                else if (what < 93) { p.health.AddHediff(HediffDefOf.Anesthetic); Arrived(p, 6, "put under"); }
                else { for (int i = 0; i < 25; i++) { var x = Pick(); if (x.needs?.rest == null) continue; x.needs.rest.CurLevel -= 0.05f; Arrived(x, 1, "25 tired at once"); } }
            }
            catch (Exception e) { PawnTableLog.Line("command failed: " + e); commandErrors++; lastError = e.GetType().Name + ": " + e.Message; }
        }
        // has it reached the table (or, without one, the pawn)?
        static void Arrived(Pawn p, int f, string what)
        {
            commands++; given.TryGetValue(what, out int n); given[what] = n + 1;
            if (store == null) return;
            Flush(); int r = Row(p); if (r < 0) return;
            ushort g = Real(p, f, out float v);
            if (store.Get(f, r) != g || f < PawnStore.Exact && store.Level(f, r) != v) { commandsWrong++; Wrong("after a command", "\"" + what + "\" to pawn number " + p.thingIDNumber + ", " + factNames[f] + ": table " + store.Get(f, r) + ", pawn " + g + (f < PawnStore.Exact ? " (" + v.ToString("R") + ")" : "")); }
        }

        // the same run without and with the tree: when do they part, and by how much
        // (kept apart for each kind of run: a colony, a fight)
        public static int Trace; static string traceKey = ""; static readonly Dictionary<string, List<(int tick, string all, string sum)>> traces = new Dictionary<string, List<(int, string, string)>>();
        static List<(int tick, string all, string sum)> TraceOf(int which) { string k = traceKey + which; if (!traces.TryGetValue(k, out var l)) traces[k] = l = new List<(int, string, string)>(); return l; }
        static string Summary()
        {
            int c = 0, down = 0, asleep = 0, draft = 0; double food = 0, rest = 0, hp = 0; var jobs = new Dictionary<string, int>();
            foreach (var p in map.mapPawns.AllPawnsSpawned) { if (p.Faction != Faction.OfPlayer) continue; c++; if (p.Downed) down++; if (!p.Awake()) asleep++; if (p.Drafted) draft++; food += p.needs?.food?.CurLevel ?? 0; rest += p.needs?.rest?.CurLevel ?? 0; hp += p.health.summaryHealth.SummaryHealthPercent; string j = p.CurJobDef?.defName ?? "none"; jobs.TryGetValue(j, out int n); jobs[j] = n + 1; }
            double q = 1.0 / Math.Max(1, c); return $"{c} colonists, {down} down, {asleep} asleep, {draft} drafted, food {food * q:0.000}, rest {rest * q:0.000}, health {hp * q:0.000}, jobs {string.Join(" ", jobs.OrderByDescending(x => x.Value).Take(6).Select(x => x.Key + " " + x.Value))}";
        }
        public static void StartTrace(int which, string key) { Trace = which; traceKey = key; if (which > 0) TraceOf(which).Clear(); }
        public static void ForgetTraces() => traces.Clear();
        // the same random numbers at the same tick in every run, however many frames were drawn in between
        static bool seeding;
        public static void SameNumbers(bool on)
        {
            if (on == seeding) return; seeding = on; var h = new Harmony(Id + ".seed"); var m = AccessTools.Method(typeof(TickManager), nameof(TickManager.DoSingleTick));
            if (on) h.Patch(m, prefix: new HarmonyMethod(typeof(PawnTableTest), nameof(SeedTick)) { priority = Priority.First }); else h.UnpatchAll(h.Id);
        }
        static void SeedTick() { Bench.SetRand(20261223UL * 1000003UL + (ulong)Find.TickManager.TicksGame); }
        public static string CompareTraces()
        {
            var a = TraceOf(Trace == 14 ? 13 : Trace == 10 ? 8 : Trace >= 8 ? 7 : 1); var b = TraceOf(Trace); string other = Trace >= 8 ? "the states table" : Trace == 2 || Trace >= 4 ? "the tree" : "methods changed, no tree"; int n = Math.Min(a.Count, b.Count), k = 0; while (k < n && a[k].all == b[k].all) k++;
            var sb = new StringBuilder("      COMPARED WITH THE UNTOUCHED GAME (" + other + "): " + (n == 0 ? "nothing to compare" : k == n ? $"every pawn the same at all {n} looks (one every 50 ticks)" : $"every pawn the same up to tick {(k == 0 ? "none" : a[k - 1].tick.ToString())}, first difference at tick {a[k].tick}") + "\n");
            foreach (int i in new[] { 0, k - 1, k, n / 2, n - 1 }.Where(x => x >= 0 && x < n).Distinct().OrderBy(x => x)) sb.AppendLine($"        tick {a[i].tick}: pawns alone: {a[i].sum}\n        {new string(' ', 5 + a[i].tick.ToString().Length)}   {other}: {b[i].sum}");
            return sb.ToString();
        }

        // where everyone is, what they do and how they feel, as one number: equal in all runs if the table changes nothing
        static string Digest()
        {
            ulong h = 14695981039346656037UL; void Mix(long x) { h = (h ^ (ulong)x) * 1099511628211UL; }
            foreach (var p in map.mapPawns.AllPawnsSpawned.OrderBy(x => x.thingIDNumber)) { Mix(p.thingIDNumber); Mix(p.Position.x * 65536L + p.Position.z); Mix(JobOf(p)); for (int f = 0; f < 3; f++) { Real(p, f, out float v); Mix(BitConverter.SingleToInt32Bits(v)); } }
            return h.ToString("x16") + ", " + map.mapPawns.AllPawnsSpawned.Count + " pawns";
        }

        public static string Report(long ticks)
        {
            if (map == null) return "      pawn table: not run\n";
            double u = 1e6 / Stopwatch.Frequency / Math.Max(1, asks); var sb = new StringBuilder();
            sb.AppendLine($"      PAWN TABLE, version {kind}: {PawnStore.Name(kind)}" + (problem == "" ? "" : "; PROBLEM: " + problem));
            sb.AppendLine("        questions, µs each: " + string.Join("; ", Enumerable.Range(0, Questions).Select(q => $"{asked[q]} {spent[q] * u:0.000}" + (q < 6 ? $" ({hits[q] / (double)Math.Max(1, asks):0} pawns)" : ""))) + $"; all together {spent.Sum() * u:0.00} µs per tick");
            if (kind > 0) sb.AppendLine($"        translator: {reads / (double)Math.Max(1, ticks):0} reads and {writes / (double)Math.Max(1, ticks):0} writes per tick; tidying {tidySpent * u:0.00} µs per tick; table {(store?.Bytes ?? 0) / 1024.0:0.0} KB for {rows} rows (making it took {allocated / 1024.0:N0} KB, with the number-to-row list)");
            if (kind > 0) sb.AppendLine($"        asked by the game's own methods: {reads:N0} times, the table's answer compared with the pawn's own value each time (the pawn's own is what they got), wrong {wrongReads:N0}; {askers.Count} different methods seen asking (one look in 997, {looks:N0} looks), most often: " + string.Join(", ", askers.OrderByDescending(x => x.Value).Take(25).Select(x => x.Key + " " + x.Value)));
            if (kind > 0) sb.AppendLine($"        CORRECT: {reads - wrongReads:N0} answers to methods, {checks - wrongValues:N0} facts, {commands - commandsWrong:N0} commands, {answersChecked - wrongAnswers:N0} searches. INCORRECT: {wrongReads:N0}, {wrongValues:N0}, {commandsWrong:N0}, {wrongAnswers:N0}" + (recorded > 0 ? " (each one's data is in PawnTableLog.txt)" : ""));
            sb.AppendLine($"        commands and effects {commands:N0} ({string.Join(", ", given.OrderByDescending(x => x.Value).Select(x => x.Key + " " + x.Value))}), errors {commandErrors}{(lastError == "" ? "" : " (last: " + lastError + ")")}" + (kind > 0 ? $"; not arrived {commandsWrong}; facts checked {checks:N0}, wrong {wrongValues:N0} (food {wrongBy[0]}, rest {wrongBy[1]}, mood {wrongBy[2]}, health {wrongBy[3]}, job {wrongBy[4]}, drafted {wrongBy[5]}, downed {wrongBy[6]}); answers checked {answersChecked:N0}, wrong {wrongAnswers:N0}" + (firstWrong == "" ? "" : "; first: " + firstWrong) : ""));
            sb.AppendLine("        " + sizes); sb.AppendLine("        everyone at the end: " + Digest()); if (Trace >= 2) sb.Append(CompareTraces());
            return sb.ToString();
        }

        // ---------------- how big a pawn is ----------------
        static readonly MethodInfo rawSize = typeof(System.Runtime.CompilerServices.RuntimeHelpers).GetMethod("GetRawObjectDataSize", BindingFlags.NonPublic | BindingFlags.Static);
        static readonly Dictionary<Type, FieldInfo[]> refFields = new Dictionary<Type, FieldInfo[]>();
        sealed class ByRef : IEqualityComparer<object> { public new bool Equals(object a, object b) => ReferenceEquals(a, b); public int GetHashCode(object o) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(o); }
        static bool Stop(object o, object root)
        {
            if (ReferenceEquals(o, root)) return false;
            if (o is Def || o is Thing || o is Map || o is Type || o is MemberInfo || o is Delegate || o is Graphic || o is Game || o is Faction || o is BodyPartRecord || o is UnityEngine.Object) return true;
            if (o is ILoadReferenceable && !(o is Hediff || o is Verb || o is Job || o is Gene || o is Ability)) return true;
            if (o is string || o is Array) return false;
            var ns = o.GetType().Namespace ?? "";
            return !(ns.StartsWith("Verse") || ns.StartsWith("RimWorld") || ns.StartsWith("System.Collections") || ns == "System");
        }
        static FieldInfo[] Refs(Type t)
        {
            if (refFields.TryGetValue(t, out var r)) return r;
            var l = new List<FieldInfo>(); for (var x = t; x != null && x != typeof(object); x = x.BaseType) foreach (var f in x.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)) if (!f.FieldType.IsPrimitive && !f.FieldType.IsEnum && !f.FieldType.IsPointer && !f.FieldType.IsByRefLike) l.Add(f);
            return refFields[t] = l.ToArray();
        }
        static long SizeOf(object o) => rawSize == null ? 24 : Convert.ToInt64(((UIntPtr)rawSize.Invoke(null, new[] { o })).ToUInt64()) + 16;
        // everything reached from it
        internal static List<object> Reach(object root, int most)
        {
            var seen = new HashSet<object>(new ByRef()); var todo = new Stack<object>(); var all = new List<object>(); todo.Push(root); seen.Add(root);
            void Look(object v, int deep)
            {
                if (v == null || v is Pointer) return; var t = v.GetType();
                if (t.IsPrimitive || t.IsEnum) return;
                if (t.IsValueType) { if (deep < 4) foreach (var f in Refs(t)) Look(f.GetValue(v), deep + 1); return; }
                if (!Stop(v, root) && seen.Add(v)) todo.Push(v);
            }
            while (todo.Count > 0 && all.Count < most)
            {
                var o = todo.Pop(); all.Add(o); var t = o.GetType();
                if (o is string) continue;
                if (o is Array arr) { if (arr.Length > 20000) continue; var e = t.GetElementType(); if (!e.IsPrimitive && !e.IsEnum) foreach (var x in arr) Look(x, 0); continue; }
                foreach (var f in Refs(t)) Look(f.GetValue(o), 0);
            }
            return all;
        }
        internal static (long bytes, int objects) Measure(object root, int most = 30000) { var l = Reach(root, most); return (l.Sum(SizeOf), l.Count); }
        // what belongs to one pawn only: whatever a second pawn leads to as well (the map's own tables, rooms, paths kept
        // for reuse) is shared and not counted
        internal static string OwnSizes(string what, List<object> roots)
        {
            if (roots.Count < 2) return what + " -";
            var reach = roots.Select(r => Reach(r, 30000)).ToList(); var times = new Dictionary<object, int>(new ByRef());
            foreach (var l in reach) foreach (var o in l) { times.TryGetValue(o, out int n); times[o] = n + 1; }
            var byType = new Dictionary<string, long>(); long b = 0, shared = 0; int c = 0;
            foreach (var kv in times) { long z = SizeOf(kv.Key); if (kv.Value > 1 || z > 100000) { shared += z; continue; } b += z; c++; string k = kv.Key.GetType().Name; byType.TryGetValue(k, out long was); byType[k] = was + z; }
            double q = 1.0 / roots.Count;
            return $"{what} {b * q / 1024.0:0.0} KB in {c * q:0} objects (most of it: {string.Join(", ", byType.OrderByDescending(x => x.Value).Take(8).Select(x => $"{x.Key} {x.Value * q / 1024.0:0.0} KB"))}; shared things left out {shared / 1048576.0:0.0} MB in all)";
        }
        static string PawnSizes(Map m)
        {
            try
            {
string One(string what, IEnumerable<Pawn> ps) => OwnSizes(what, ps.OrderBy(p => p.thingIDNumber).Take(40).Cast<object>().ToList());
                return "a pawn in the game's memory (average of 40, with all its own parts, without its clothes): " + One("colonist", m.mapPawns.FreeColonistsSpawned) + ", " + One("animal", m.mapPawns.AllPawnsSpawned.Where(p => p.RaceProps.Animal)) + (rawSize == null ? " (sizes not available)" : "");
            }
            catch (Exception e) { return "pawn sizes: " + e.Message; }
        }
    }
}
