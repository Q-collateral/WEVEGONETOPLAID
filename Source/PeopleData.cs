using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;
using GoneToPlaid.Benchmark;

namespace GoneToPlaid
{
    // Only in tests: what does it take to make one person? Needed to hand the rows of the shrine table to several cores.
    //  1  the people of the shrines are recorded (nothing added to the game's code)
    //  2  every part of making a pawn is timed, step by step of the map; for every row of the table: time, numbers given out, dice thrown, memory asked for
    //  3  as 2, and for the first rows: which shared fields, lists and caches of the game are different afterwards. Those are what every core needs for itself, or what has to wait for the end
    public static class PeopleData
    {
        public static int Level; static string dir = "", name = ""; static readonly CultureInfo Inv = CultureInfo.InvariantCulture; static readonly StringBuilder rowsText = new StringBuilder(); static Harmony h; static bool started;
        public static void Begin(int level, string folder, string test) { End(); Level = level; dir = folder; name = test; rowsText.Clear(); parts.Clear(); changedBy.Clear(); probed = 0; started = false; if (level >= 2) try { Timers(); } catch (Exception e) { Night.Note("the timers for people: " + e.Message); } }
        public static void End() { if (h != null) { try { h.UnpatchAll(h.Id); } catch { } h = null; } Level = 0; watch = null; before = null; }

        // ---- the parts
        sealed class Acc { public long n, ticks, bytes; public int deep; } static readonly Dictionary<(string step, string part), Acc> parts = new Dictionary<(string, string), Acc>();
        static readonly (Type t, string[] m)[] what =
        {
            (typeof(PawnGenerator), new[] { "GeneratePawn", "GenerateNewPawnInternal", "TryGenerateNewPawnInternal", "GenerateRandomAge", "GenerateTraits", "GenerateBodyType", "GenerateGenes", "GenerateSkills", "GeneratePawnRelations", "GenerateInitialHediffs", "GetXenotypeForGeneratedPawn", "RedressPawn", "ChanceToRedressAnyWorldPawn" }),
            (typeof(PawnBioAndNameGenerator), new[] { "GiveAppropriateBioAndNameTo", "GeneratePawnName", "GenerateFullPawnName", "FillBackstorySlotShuffled", "TryGetRandomUnusedSolidName", "TryGetRandomUnusedSolidBioFor" }), (typeof(PawnApparelGenerator), new[] { "GenerateStartingApparelFor", "GenerateWorkingPossibleApparelSetFor" }), (typeof(PawnWeaponGenerator), new[] { "TryGenerateWeaponFor" }), (typeof(PawnInventoryGenerator), new[] { "GenerateInventoryFor" }),
            (typeof(PawnTechHediffsGenerator), new[] { "GenerateTechHediffsFor" }), (typeof(PawnComponentsUtility), new[] { "CreateInitialComponents", "AddAndRemoveDynamicComponents" }), (typeof(HealthUtility), new[] { "DamageUntilDead", "DamageUntilDowned" }), (typeof(ThingSetMaker_MapGen_AncientPodContents), new[] { "GiveRandomLootInventoryForTombPawn" }), (typeof(Pawn_NeedsTracker), new[] { "SetInitialLevels" }), (typeof(Pawn_WorkSettings), new[] { "EnableAndInitialize" }),
            (typeof(Scenario), new[] { "Notify_PawnGenerated" }), (typeof(Ideo), new[] { "Notify_MemberGenerated" }), (typeof(WorldPawns), new[] { "PassToWorld", "AddPawn" }), (typeof(ThingMaker), new[] { "MakeThing" }), (typeof(AgeInjuryUtility), new[] { "GenerateRandomOldAgeInjuries" }), (typeof(MapPawns), new[] { "RegisterPawn" }), (typeof(WildAnimalSpawner), new[] { "SpawnRandomWildAnimalAt" }), (typeof(RCellFinder), new[] { "RandomAnimalSpawnCell_MapGen" }),
        };
        static void Timers()
        {
            h = new Harmony("plaid.peopledata"); var a = new HarmonyMethod(typeof(PeopleData), nameof(In)) { priority = Priority.First + 100 }; var b = new HarmonyMethod(typeof(PeopleData), nameof(Out)) { priority = Priority.Last - 100 };
            foreach (var (t, names) in what) foreach (var m in AccessTools.GetDeclaredMethods(t)) if (names.Contains(m.Name) && !m.IsAbstract && !m.IsGenericMethod) try { h.Patch(m, prefix: a, finalizer: b); } catch (Exception e) { Night.Note("no timer for " + m.Name + ": " + e.Message); }
        }
        struct Mark { public Acc a; public long t, b; }
        static void In(MethodBase __originalMethod, out Mark __state) { __state = default; if (!Making.On) return; var k = (StepGc.current ?? "", __originalMethod.DeclaringType.Name + "." + __originalMethod.Name); if (!parts.TryGetValue(k, out var a)) parts[k] = a = new Acc(); a.n++; if (a.deep++ > 0) return; __state = new Mark { a = a, t = Stopwatch.GetTimestamp(), b = GC.GetAllocatedBytesForCurrentThread() }; }
        static void Out(MethodBase __originalMethod, Mark __state) { if (!Making.On) return; if (parts.TryGetValue((StepGc.current ?? "", __originalMethod.DeclaringType.Name + "." + __originalMethod.Name), out var a) && a.deep > 0) a.deep--; if (__state.a == null) return; __state.a.ticks += Stopwatch.GetTimestamp() - __state.t; __state.a.bytes += GC.GetAllocatedBytesForCurrentThread() - __state.b; }

        // ---- the rows of the table
        static long t0, b0; static int[] ids0; static int dice0, world0; static readonly AccessTools.FieldRef<uint> dice = Dice(); static AccessTools.FieldRef<uint> Dice() { try { return AccessTools.StaticFieldRefAccess<uint>(AccessTools.Field(typeof(Rand), "iterations")); } catch { return null; } }
        static readonly FieldInfo[] idFields = AccessTools.GetDeclaredFields(typeof(UniqueIDsManager)).Where(f => f.FieldType == typeof(int) && !f.IsStatic).ToArray(); static int[] Ids() { var u = Find.UniqueIDsManager; return idFields.Select(f => (int)f.GetValue(u)).ToArray(); }
        public static void Row(int i, object kind)
        {
            if (Level == 0) return; if (!started) { started = true; if (Level == 1) { if (!Recorder.Recording) Recorder.Start("night-" + name + "-people"); } else rowsText.Append("row\tkind\tms\tthings\tpeople\trelatives\tto_the_world\tdice\tKB\tinjuries\tclothes\tcarried\t" + string.Join("\t", idFields.Select(f => f.Name)) + "\n"); recordedFrom = Stopwatch.GetTimestamp(); }
            if (Level == 1) { if (Recorder.Recording && (Stopwatch.GetTimestamp() - recordedFrom) / (double)Stopwatch.Frequency > 20) Recorded(); return; }
            if (Level >= 3 && i < 36) try { before = Shared(); } catch (Exception e) { Night.Note("the shared fields: " + e.Message); before = null; Level = 2; }
            ids0 = Ids(); dice0 = dice == null ? 0 : (int)dice(); world0 = Find.WorldPawns.AllPawnsAliveOrDead.Count; b0 = GC.GetAllocatedBytesForCurrentThread(); t0 = Stopwatch.GetTimestamp();
        }
        static long recordedFrom; static void Recorded() { Night.Note(name + ": the people were recorded: " + Path.GetFileName(Recorder.Stop() ?? "nothing")); Level = 0; }
        public static void RowDone(int i, object kind, List<Thing> l)
        {
            if (Level < 2) return; double ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency; long kb = GC.GetAllocatedBytesForCurrentThread() - b0 >> 10; int d = dice == null ? 0 : (int)dice() - dice0; var now = Ids(); int people = 0, rel = 0, inj = 0, wear = 0, carry = 0; foreach (var t in l) if (t is Pawn p) { people++; rel += p.relations?.DirectRelations?.Count ?? 0; inj += p.health?.hediffSet?.hediffs?.Count ?? 0; wear += p.apparel?.WornApparelCount ?? 0; carry += p.inventory?.innerContainer?.Count ?? 0; }
            rowsText.Append(i).Append('\t').Append(kind).Append('\t').Append(ms.ToString("0.000", Inv)).Append('\t').Append(l.Count).Append('\t').Append(people).Append('\t').Append(rel).Append('\t').Append(Find.WorldPawns.AllPawnsAliveOrDead.Count - world0).Append('\t').Append(d).Append('\t').Append(kb).Append('\t').Append(inj).Append('\t').Append(wear).Append('\t').Append(carry); for (int k = 0; k < now.Length; k++) rowsText.Append('\t').Append(now[k] - ids0[k]); rowsText.Append('\n');
            if (before != null) { try { Differences(before, Shared()); } catch (Exception e) { Night.Note("the shared fields: " + e.Message); } before = null; }
        }

        // ---- what is different afterwards
        static Dictionary<string, long> before; static List<(string label, FieldInfo f)> watch; static int probed; static readonly Dictionary<string, int> changedBy = new Dictionary<string, int>();
        static void Differences(Dictionary<string, long> a, Dictionary<string, long> b) { probed++; foreach (var kv in b) if (!a.TryGetValue(kv.Key, out long v) || v != kv.Value) changedBy[kv.Key] = changedBy.TryGetValue(kv.Key, out int n) ? n + 1 : 1; }
        static bool Ours(Type t) => t != null && t.Namespace != null && (t.Namespace.StartsWith("Verse") || t.Namespace.StartsWith("RimWorld"));
        static readonly Dictionary<Type, FieldInfo[]> fieldsOf = new Dictionary<Type, FieldInfo[]>(); static FieldInfo[] Fields(Type t) { if (fieldsOf.TryGetValue(t, out var r)) return r; var l = new List<FieldInfo>(); for (var x = t; x != null && x != typeof(object); x = x.BaseType) l.AddRange(x.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly).Where(f => !f.FieldType.IsPointer && !typeof(Delegate).IsAssignableFrom(f.FieldType))); return fieldsOf[t] = l.ToArray(); }
        static readonly Dictionary<Type, FieldInfo> versionOf = new Dictionary<Type, FieldInfo>(); static FieldInfo Version(Type t) { if (versionOf.TryGetValue(t, out var f)) return f; f = null; for (var x = t; x != null && f == null; x = x.BaseType) f = x.GetField("_version", BindingFlags.Instance | BindingFlags.NonPublic); return versionOf[t] = f; }
        static long Mix(long h, long v) => (h ^ v) * 1099511628211L;
        static long Sign(object v, int deeper)
        {
            if (v == null) return 1; var t = v.GetType(); if (t.IsPrimitive || t.IsEnum || v is string) return v.GetHashCode(); if (v is StringBuilder sb) { long q = sb.Length; int n = Math.Min(200, sb.Length); for (int i = 0; i < n; i++) q = Mix(q, sb[i]); return Mix(q, sb.Capacity); }
            if (v is Array a) { long q = Mix(RuntimeHelpers.GetHashCode(a), a.Length); if (a.Length <= 4096 && a.Rank == 1) foreach (var x in a) q = Mix(q, x == null ? 0 : x.GetType().IsPrimitive ? x.GetHashCode() : x.GetType().IsValueType ? 0 : RuntimeHelpers.GetHashCode(x)); return q; }
            var ver = Version(t); if (ver != null) return Mix(Mix(RuntimeHelpers.GetHashCode(v), Convert.ToInt64(ver.GetValue(v))), v is ICollection c ? c.Count : 0); if (t.IsValueType) { long q = 7; if (deeper > 0) foreach (var f in Fields(t)) q = Mix(q, Sign(f.GetValue(v), deeper - 1)); return q; }
            long s = RuntimeHelpers.GetHashCode(v); if (deeper > 0 && Ours(t) && !(v is Def) && !(v is Thing) && !(v is Map) && !(v is Game) && !(v is World)) foreach (var f in Fields(t)) s = Mix(s, Sign(f.GetValue(v), deeper - 1)); return s;
        }
        static Dictionary<string, long> Shared()
        {
            if (watch == null)
            {
                watch = new List<(string, FieldInfo)>(); string list = Path.Combine(Night.Root, "people_fields.txt"); if (File.Exists(list)) foreach (var line in File.ReadLines(list)) { int k = line.IndexOf("::", StringComparison.Ordinal); if (k < 0) continue; try { var t = AccessTools.TypeByName(line.Substring(0, k).Replace('/', '+')); var f = t?.GetField(line.Substring(k + 2).Trim(), BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic); if (f != null && !f.IsLiteral && !t.ContainsGenericParameters) watch.Add((t.Name + "." + f.Name, f)); } catch { } } Night.Note(name + ": " + watch.Count + " shared fields are watched");
            }
            var r = new Dictionary<string, long>(1 << 15); foreach (var (label, f) in watch) try { r["shared  " + label] = Sign(f.GetValue(null), 2); } catch { }
            var seen = new HashSet<object>(ReferenceEqualityComparer.Instance); void Walk(string label, object o, int deeper) { if (o == null || deeper < 0 || !seen.Add(o) || r.Count > 400000) return; foreach (var f in Fields(o.GetType())) { object v; try { v = f.GetValue(o); } catch { continue; } string to = label + "." + f.Name; long s = Sign(v, 0); r[to] = r.TryGetValue(to, out long was) ? Mix(was, s) : s; if (v == null || v is string || v is Def || v is Thing || v is Map || v is Game || v is World || v is Array) continue; if (v is IList l && l.Count <= 60) { foreach (var x in l) if (x != null && Ours(x.GetType()) && !(x is Def) && !(x is Thing) && !x.GetType().IsValueType) Walk(to + "[]", x, deeper - 1); } else if (Ours(v.GetType()) && !v.GetType().IsValueType) Walk(to, v, deeper - 1); } }
            foreach (var (label, get) in new (string, Func<object>)[] { ("numbers", () => Find.UniqueIDsManager), ("world  people", () => Find.WorldPawns), ("world  factions", () => Find.FactionManager), ("world  beliefs", () => Find.IdeoManager), ("game  tales", () => Find.TaleManager), ("game  log", () => Find.PlayLog), ("game  battles", () => Find.BattleLog), ("game  events", () => Find.HistoryEventsManager), ("game  quests", () => Find.QuestManager), ("game  storyteller", () => Find.Storyteller), ("game  watcher", () => Find.StoryWatcher), ("game  start", () => Find.GameInitData), ("game  relations", () => Find.RelationshipRecords) }) try { Walk(label, get(), 4); } catch { }
            try { foreach (var c in Current.Game.components) Walk("game  " + c.GetType().Name, c, 2); } catch { } try { foreach (var c in Find.World.components) Walk("world  " + c.GetType().Name, c, 2); } catch { }
            foreach (var dt in GenDefDatabase.AllDefTypesWithDatabases()) try { foreach (var d in GenDefDatabase.GetAllDefsInDatabaseForDef(dt)) foreach (var f in Fields(d.GetType())) { string to = "kinds  " + d.GetType().Name + "." + f.Name; long s = Mix(d.index, Sign(f.GetValue(d), 1)); r[to] = r.TryGetValue(to, out long was) ? Mix(was, s) : s; } } catch { }
            return r;
        }

        // when the map is made
        public static void Write()
        {
            if (Level == 0 && rowsText.Length == 0 && parts.Count == 0) return; if (Level == 1 && Recorder.Recording) Recorded(); string F(string n) => Path.Combine(dir, n);
            try
            {
                if (rowsText.Length > 0) File.WriteAllText(F("people_rows.tsv"), rowsText.ToString()); if (parts.Count > 0) { var s = new StringBuilder("step\tpart\ttimes\tms\tms_each\tKB_each\n"); foreach (var kv in parts.OrderBy(x => x.Key.step).ThenByDescending(x => x.Value.ticks)) { double ms = kv.Value.ticks * 1000.0 / Stopwatch.Frequency; s.Append(kv.Key.step).Append('\t').Append(kv.Key.part).Append('\t').Append(kv.Value.n).Append('\t').Append(ms.ToString("0.0", Inv)).Append('\t').Append((ms / Math.Max(1, kv.Value.n)).ToString("0.0000", Inv)).Append('\t').Append((kv.Value.bytes / 1024.0 / Math.Max(1, kv.Value.n)).ToString("0.0", Inv)).Append('\n'); } File.WriteAllText(F("people_parts.tsv"), s.ToString()); }
                if (probed > 0) File.WriteAllText(F("people_shared.tsv"), "what\tdifferent_after\tof\n" + string.Join("\n", changedBy.OrderByDescending(x => x.Value).ThenBy(x => x.Key).Select(x => x.Key + "\t" + x.Value + "\t" + probed)) + "\n");
                Night.Note($"{name}: people: {rowsText.ToString().Count(c => c == '\n') - 1:N0} rows, {parts.Count} parts timed, {changedBy.Count} shared things changed by {probed} rows");
            }
            catch (Exception e) { Night.Note("the data about people couldn't be written: " + e.Message); } End(); rowsText.Clear(); parts.Clear(); changedBy.Clear();
        }
    }
}
