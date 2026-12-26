using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.Profile;

namespace GoneToPlaid
{
    // People asleep in the ancient caskets of a large map. The game makes them with the map, although nobody can see them, nothing about them changes and most are never woken: 2,000 on a map of 4000 x 4000, 329 objects and 20.7 KB each.
    // Here such a person stays one row of a table until somebody needs him: the seed, what kind of sleeper, a block of numbers kept free for him, and when the map was made. The same seed always gives the same person, so he is made when his casket is opened, attacked or destroyed.
    // After that he is an ordinary person and never goes back. The answers in between come from the row: yes, there is somebody in it; no, there is no room for anybody else; what is inside is unknown.
    // Whoever goes through the containers of the map (the lists of all pawns) passes a row by: he isn't anybody yet.
    // A row is saved as one line with its casket. Without this mod the game reads past that line and the casket is empty, so there is a button that makes everybody first.
    // Only for shrines of maps that are made from a table (ShrineTable). The caskets of ancient complexes are used by the game while it makes the map, those stay as they are.
    public static class Sleepers
    {
        public const int Numbers = 256;      // numbers kept free for one casket: a person with all he has needs about 40 (measured); if they run out, the game's counter goes on
        readonly struct Row { public readonly int seed, first, made; public readonly byte kind; public Row(int s, int f, int m, byte k) { seed = s; first = f; made = m; kind = k; } }
        static readonly Dictionary<int, Row> rows = new Dictionary<int, Row>(); static bool answers; public static bool Off; public static string status = "not started";
        public static long kept, built, people, passed, dropped, ranOut; public static double ms, longest; public static int mostNumbers; public static int Count => rows.Count;
        public static void Zero() { again = failed = refused = 0; kept = built = people = passed = dropped = ranOut = 0; ms = longest = 0; mostNumbers = 0; }
        public static string Report() => kept + built == 0 ? "" : $"people asleep in caskets as rows ({status}): {kept:N0} kept as a row, {built:N0} caskets filled later with {people:N0} people and things in {ms:0.0} ms (longest {longest:0.00} ms, most numbers used {mostNumbers}{(ranOut > 0 ? $", ran out {ranOut} times" : "")}), {dropped:N0} gone with their map or casket, {rows.Count:N0} still asleep{(again + failed > 0 ? $"; made by the game's own code after a failure {again:N0}, NOT MADE {failed:N0}" : "")}";
        public static bool Can => answers && !Off && PlaidMod.Settings.speedSleepers && PeopleData.Level == 0;      // (the recorder of people wants to see them all)
        // for comparing two maps
        public static string Print() { long h = 17; foreach (var k in rows.OrderBy(x => x.Key)) { h = h * 31 + k.Key; h = h * 31 + k.Value.seed; h = h * 31 + k.Value.first; h = h * 31 + k.Value.made; h = h * 31 + k.Value.kind; } return rows.Count + " " + h.ToString("x16"); }
        internal static bool Has(Building_Casket c) => rows.Count != 0 && c != null && rows.ContainsKey(c.thingIDNumber);

        // ---------------------------------------------------------------- putting them to sleep
        static readonly FieldInfo counter = AccessTools.Field(typeof(UniqueIDsManager), "nextThingID");
        // false: not possible, the people are made now
        internal static bool Keep(int seed, List<Building_AncientCryptosleepCasket> casket, List<ThingSetMakerParams> what, Action<int> now)
        {
            if (!Can || counter == null) return false; var ids = Find.UniqueIDsManager; int first = (int)counter.GetValue(ids), n = casket.Count; if ((long)first + (long)n * Numbers > int.MaxValue - 100000000) return false; counter.SetValue(ids, first + n * Numbers); int tick = Find.TickManager.TicksGame;
            for (int i = 0; i < n; i++)
            {
                var c = casket[i]; var k = what[i].podContentsType; if (c == null || c.Destroyed) continue; if (k == PodContentsType.Empty) continue; if (k == null || (int)k.Value < 0 || (int)k.Value > 255 || c.GetType() != typeof(Building_AncientCryptosleepCasket)) { now(i); continue; }
                rows[c.thingIDNumber] = new Row(PeopleCores.RowSeed(seed, i), first + i * Numbers, tick, (byte)k.Value); kept++;
            }
            return true;
        }

        // ---------------------------------------------------------------- waking them up
        static bool making, asking; static int next, left, asleep;
        // The row is only given up when everything is in the casket. While it is being worked on it isn't in the table (the casket has to accept its people); if it goes wrong, whatever was made is taken away again and the row goes back.
        // First the quick way, then once more with nothing but the game's own code. `ask`: only somebody who looks at it, he doesn't try again and again.
        public static bool Build(Building_Casket c, bool ask = false)
        {
            if (rows.Count == 0 || c == null || ask && wrong.Contains(c.thingIDNumber) || !rows.Remove(c.thingIDNumber, out var r)) return false; bool ok = false; Exception first = null, second = null;
            try { ok = Try(c, r, false, out first) || Try(c, r, true, out second); } finally { if (!ok) rows[c.thingIDNumber] = r; }
            if (ok) { wrong.Remove(c.thingIDNumber); if (first != null) { again++; Log.Warning("[Gone to Plaid] The people of a casket were made by the game's own code, because the quick way failed: " + first); } return true; }
            failed++; if (wrong.Add(c.thingIDNumber)) Log.Error("[Gone to Plaid] The people of a casket couldn't be made. It keeps its place in the list, so nothing is lost: open it again later, and don't remove this mod while it is like that. " + second + "\nBefore that: " + first); return false;
        }
        static readonly HashSet<int> wrong = new HashSet<int>(); public static long again, failed, refused;
        static bool Try(Building_Casket c, Row r, bool game, out Exception why)
        {
            why = null; List<Thing> l = null; bool wasOff = QuickPeople.Off; long t0 = Stopwatch.GetTimestamp(); var (wasMaking, wasNext, wasLeft, wasAsleep) = (making, next, left, asleep); asleep = Math.Max(0, Find.TickManager.TicksGame - r.made); making = true; turn++; next = r.first; left = Numbers; Rand.PushState(r.seed);
            try
            {
                // (as in RoomGenUtility.SpawnCryptoCasket: what the casket doesn't take is thrown away)
                if (game) QuickPeople.Off = true; l = ThingSetMakerDefOf.MapGen_AncientPodContents.root.Generate(new ThingSetMakerParams { podContentsType = (PodContentsType)r.kind }); int inside = 0; foreach (var t in l) if (Put(c, t)) inside++; else refused++;
                if (l.Count > 0 && inside == 0) throw new InvalidOperationException("the casket took none of " + l.Count + " people and things"); built++; people += l.Count; return true;
            }
            catch (Exception e) { why = e; try { Empty(c); if (l != null) foreach (var t in l) Away(t); } catch (Exception x) { Log.Warning("[Gone to Plaid] Taking away what was made for a casket: " + x); } return false; }
            finally { QuickPeople.Off = wasOff; Rand.PopState(); if (left <= 0) ranOut++; mostNumbers = Math.Max(mostNumbers, Numbers - Math.Max(left, 0)); (making, next, left, asleep) = (wasMaking, wasNext, wasLeft, wasAsleep); double t = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency; ms += t; longest = Math.Max(longest, t); }
        }
        internal static bool Put(Building_Casket c, Thing t) { if (c.TryAcceptThing(t, false)) return true; Away(t); return false; }
        internal static void Away(Thing t) { if (t == null) return; if (t is Pawn p) { if (!p.Discarded) { p.holdingOwner?.Remove(p); Find.WorldPawns.PassToWorld(p, RimWorld.Planet.PawnDiscardDecideMode.Discard); } } else if (!t.Destroyed) t.Destroy(); }
        internal static void Empty(Building_Casket c) { var h = c.GetDirectlyHeldThings(); for (int k = h.Count - 1; k >= 0; k--) Away(h[k]); }
        public struct Made { public int caskets, failed, left; public long people; public bool All => left == 0; }
        // everybody of every map. What is left afterwards would be lost without this mod.
        public static Made BuildAll()
        {
            var r = new Made(); if (rows.Count == 0 || Current.Game == null) return r; long before = people; foreach (var m in Find.Maps) foreach (var t in m.listerThings.ThingsOfDef(ThingDefOf.AncientCryptosleepCasket).ToList()) if (t is Building_Casket c && Has(c)) if (Build(c)) r.caskets++; else r.failed++;
            r.left = rows.Count; r.people = people - before; return r;
        }
        // for the button in the settings
        public static void BuildAllAndTell()
        {
            var r = BuildAll(); Messages.Message(r.All ? $"{r.caskets:N0} caskets were filled ({r.people:N0} people and things). Save the game now if you want to remove the mod." : $"{r.caskets:N0} caskets were filled, {r.left:N0} were not. DON'T remove the mod yet: those caskets would be empty. The log says why.", r.All ? RimWorld.MessageTypeDefOf.NeutralEvent : RimWorld.MessageTypeDefOf.RejectInput, false);
        }
        static void Forget() { rows.Clear(); wrong.Clear(); sorted.Clear(); own.Clear(); }

        // Everybody gets the numbers that were kept free for him: the shape of his head, for instance, comes from his number.
        static bool NextNumber(ref int __result) { if (!making) return true; if (left <= 0) { left--; return true; } left--; __result = next++; return false; }
        // When was he born? The game counts back from today. For a sleeper today is the day his map was made: the time asleep counts for the calendar, not for the body.
        public static int Today() => GenTicks.TicksAbs - (making ? asleep : 0);
        static IEnumerable<CodeInstruction> Born(IEnumerable<CodeInstruction> code) { var get = AccessTools.PropertyGetter(typeof(GenTicks), nameof(GenTicks.TicksAbs)); foreach (var c in code) { if (c.Calls(get)) { c.opcode = OpCodes.Call; c.operand = AccessTools.Method(typeof(Sleepers), nameof(Today)); swapped++; } yield return c; } }
        // The list of ready-made names is put in a new order each time a name is taken from it, so what somebody is called would depend on who was made before. Here it always starts in the order of the alphabet.
        static readonly Dictionary<int, NameTriple[]> sorted = new Dictionary<int, NameTriple[]>(); static readonly Dictionary<int, (List<NameTriple> list, int of)> own = new Dictionary<int, (List<NameTriple>, int)>(); static int turn;
        static bool ReadyNames(GenderPossibility __0, ref List<NameTriple> __result)
        {
            if (!making || asking) return true; List<NameTriple> l; asking = true; try { l = PawnNameDatabaseSolid.GetListForGender(__0); } finally { asking = false; } if (l == null) return true;
            if (!sorted.TryGetValue((int)__0, out var a) || a.Length != l.Count) { a = l.ToArray(); Array.Sort(a, (x, y) => { int d = string.CompareOrdinal(x.First, y.First); if (d == 0) d = string.CompareOrdinal(x.Last, y.Last); return d != 0 ? d : string.CompareOrdinal(x.Nick, y.Nick); }); sorted[(int)__0] = a; }
            // (the same list again for this casket: whoever is made second takes from the order the first one left, as in the game)
            own.TryGetValue((int)__0, out var o); if (o.list == null || o.of != turn) { o.list ??= new List<NameTriple>(); o.list.Clear(); o.list.AddRange(a); o.of = turn; own[(int)__0] = o; } __result = o.list; return false;
        }

        // ---------------------------------------------------------------- the answers from the row
        static void AnyContents(Building_Casket __instance, ref bool __result) { if (!__result && Has(__instance)) __result = true; }
        static void Needed(Building_Casket __instance) { if (rows.Count != 0) Build(__instance, ask: true); }
        static bool NoRoom(Building_Casket __instance, ref bool __result) { if (!Has(__instance)) return true; __result = false; return false; }
        static readonly AccessTools.FieldRef<Building_Casket, bool> known = AccessTools.FieldRefAccess<Building_Casket, bool>("contentsKnown");
        static bool NotClaimable(Building_Casket __instance, ref AcceptanceReport __result) { if (!Has(__instance)) return true; if (known(__instance) && Build(__instance, ask: true)) return true; __result = false; return false; }
        static void Told(Building_Casket __instance) { if (Has(__instance) && known(__instance)) Build(__instance, ask: true); }
        static readonly Func<Building_AncientCryptosleepCasket, IEnumerable<Building_AncientCryptosleepCasket>> group = AccessTools.MethodDelegate<Func<Building_AncientCryptosleepCasket, IEnumerable<Building_AncientCryptosleepCasket>>>(AccessTools.Method(typeof(Building_AncientCryptosleepCasket), "UnopenedCasketsInGroup"));
        // opening one opens every unopened casket of its group
        static void Opened(Building_AncientCryptosleepCasket __instance) { if (rows.Count == 0) return; bool all = !known(__instance); Build(__instance); if (all && __instance.Spawned) foreach (var c in group(__instance).ToList()) Build(c); }
        // the game's own question: is this harm done by somebody with a side? then they come out
        static void Hit(Building_AncientCryptosleepCasket __instance, ref DamageInfo __0) { if (Has(__instance) && __0.Def.harmsHealth && __0.Instigator?.Faction != null) Build(__instance); }
        static void Broken(Building_Casket __instance, DestroyMode __0) { if (!Has(__instance)) return; if ((__0 == DestroyMode.KillFinalize || __0 == DestroyMode.Deconstruct) && Build(__instance)) return; if (rows.Remove(__instance.thingIDNumber)) dropped++; }
        // the game asks for the contents each frame while the casket is selected, but only shows them for caskets of the player
        public static Thing Shown(Building_Casket c) => Has(c) && !c.Faction.IsPlayerSafe() ? null : c.ContainedThing;
        public static int InIt(Building_Casket c) { int n = c.GetDirectlyHeldThings().Count; return n == 0 && Has(c) ? 1 : n; }
        // For the tests in the game: some groups are really opened, shot at, destroyed and taken down
        public static string Trial(Map map, int groups)
        {
            if (rows.Count == 0) return "sleepers: none on this map"; int before = rows.Count, spawned = map.mapPawns.AllPawnsSpawnedCount, errors = Benchmark.Bench.errorsSeen, k = 0; var s = new System.Text.StringBuilder(); var times = new double[4]; var n = new int[4]; string[] how = { "opened", "shot at", "destroyed", "taken down" };
            var by = map.listerThings.ThingsOfDef(ThingDefOf.AncientCryptosleepCasket).OfType<Building_AncientCryptosleepCasket>().Where(Has).GroupBy(c => c.groupID).Where(g => g.Key != -1).OrderBy(g => g.Key).Take(groups).Select(g => g.OrderBy(c => c.thingIDNumber).ToList()).ToList(); var enemy = Find.FactionManager.RandomEnemyFaction(); var him = PawnGenerator.GeneratePawn(new PawnGenerationRequest(enemy.RandomPawnKind(), enemy));
            foreach (var g in by)
            {
                int w = k++ % 4; var c = g[0]; var p = c.Position; long t0 = Stopwatch.GetTimestamp();
                try { if (w == 0) c.Open(); else if (w == 1) c.TakeDamage(new DamageInfo(DamageDefOf.Bullet, 10f, 0f, -1f, him)); else c.Destroy(w == 2 ? DestroyMode.KillFinalize : DestroyMode.Deconstruct); } catch (Exception e) { s.Append($"; {how[w]} at {p}: {e.GetType().Name} {e.Message}"); }
                double ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency; times[w] += ms; n[w]++; int left = w < 2 ? g.Count(x => !x.Destroyed && x.HasAnyContents) : Has(c) ? 1 : 0; if (left > 0) s.Append(w == 1 && !Has(c) && !c.GetDirectlyHeldThings().Any(x => x is Pawn) ? $"; shot at at {p}: nobody alive in that one, so its {left} neighbours sleep on, as in the game" : $"; {how[w]} at {p}: {left} still have somebody in them");
            }
            return $"sleepers: {before} rows, {by.Count} groups woken ({string.Join(", ", how.Select((x, i) => $"{n[i]} {x} in {times[i] / Math.Max(1, n[i]):0.0} ms each"))}), rows now {rows.Count}, {map.mapPawns.AllPawnsSpawnedCount - spawned:+0;-0;0} on the map, errors {Benchmark.Bench.errorsSeen - errors}{s}; {Report()}";
        }
        static void MapGone(Map __0) { if (rows.Count == 0 || __0?.listerThings == null) return; foreach (var t in __0.listerThings.ThingsOfDef(ThingDefOf.AncientCryptosleepCasket)) if (rows.Remove(t.thingIDNumber)) dropped++; }

        static int swapped;
        static IEnumerable<CodeInstruction> Buttons(IEnumerable<CodeInstruction> code) { var get = AccessTools.PropertyGetter(typeof(Building_Casket), "ContainedThing"); foreach (var c in code) { if (c.Calls(get)) { c.opcode = OpCodes.Call; c.operand = AccessTools.Method(typeof(Sleepers), nameof(Shown)); swapped++; } yield return c; } }
        // "casket.innerContainer.Count" becomes "how many are in it", with the row counted
        static IEnumerable<CodeInstruction> Counted(IEnumerable<CodeInstruction> code)
        {
            var l = code.ToList(); var held = AccessTools.Field(typeof(Building_Casket), "innerContainer"); var count = AccessTools.PropertyGetter(typeof(ThingOwner), "Count");
            for (int i = 0; i + 1 < l.Count; i++) if (l[i].LoadsField(held) && l[i + 1].Calls(count)) { l[i].opcode = OpCodes.Nop; l[i].operand = null; l[i + 1].opcode = OpCodes.Call; l[i + 1].operand = AccessTools.Method(typeof(Sleepers), nameof(InIt)); swapped++; }
            return l;
        }

        // ---------------------------------------------------------------- saving and loading: one line with the casket
        static void Exposed(Building_AncientCryptosleepCasket __instance)
        {
            if (Scribe.mode == LoadSaveMode.Saving) { if (!rows.TryGetValue(__instance.thingIDNumber, out var r)) return; string s = string.Join(",", r.seed, r.first, r.made, r.kind); Scribe_Values.Look(ref s, "asleep"); }
            else if (Scribe.mode == LoadSaveMode.LoadingVars)
            {
                string s = null; Scribe_Values.Look(ref s, "asleep"); if (string.IsNullOrEmpty(s)) return; var a = s.Split(',');
                if (a.Length == 4 && int.TryParse(a[0], out int seed) && int.TryParse(a[1], out int first) && int.TryParse(a[2], out int made) && byte.TryParse(a[3], out byte kind)) rows[__instance.thingIDNumber] = new Row(seed, first, made, kind); else Log.Warning("[Gone to Plaid] The sleeper of a casket couldn't be read: " + s);
            }
        }
        // (only when something of the game has changed: then nobody is left as a row)
        static void Loaded() { if (rows.Count == 0 || answers) return; var r = BuildAll(); if (r.caskets > 0) Log.Message($"[Gone to Plaid] {r.caskets} caskets with sleepers were filled now: {status}"); if (!r.All) Log.Error($"[Gone to Plaid] {r.left} caskets with sleepers couldn't be filled. They stay in the save as they are."); }

        // ---------------------------------------------------------------- the game's code has to be the one this was made for
        internal static readonly (Type type, string name, ulong shape)[] of =
        {
            (typeof(Building_Casket), "get_HasAnyContents", 0x76b234fa4149d32b), (typeof(Building_Casket), "get_ContainedThing", 0x913209d30fce1b3f), (typeof(Building_Casket), "get_CanOpen", 0x67cfa2b9dc7193eb), (typeof(Building_Casket), "get_SearchableContents", 0x10e70cbeffda3a9f), (typeof(Building_Casket), "Open", 0x739ba68f474cb3e7), (typeof(Building_Casket), "SpawnSetup", 0x7607f04377c595cd), (typeof(Building_Casket), "ClaimableBy", 0xbce99ef1de934406), (typeof(Building_Casket), "Accepts", 0x956a6cbdaafe1e58), (typeof(Building_Casket), "TryAcceptThing", 0x1c49bb251b2c5dcc), (typeof(Building_Casket), "Destroy", 0xcddaf29af7172329), (typeof(Building_Casket), "EjectContents", 0xf6b2c6396217eb18), (typeof(Building_Casket), "GetInspectString", 0x88b14804375619b9), (typeof(Building_Casket), "GetDirectlyHeldThings", 0x10e70cbeffda3a9f), (typeof(Building_Casket), "ExposeData", 0x45027e034b15d546), (typeof(Building_AncientCryptosleepCasket), "ExposeData", 0x8cee44b80c889225), (typeof(Building_AncientCryptosleepCasket), "PreApplyDamage", 0x7ce01609b135e7b2), (typeof(Building_AncientCryptosleepCasket), "EjectContents", 0x0200658345853791), (typeof(Building_AncientCryptosleepCasket), "UnopenedCasketsInGroup", 0x570d479fb4b17026), (typeof(Building_CryptosleepCasket), "EjectContents", 0x7c38ef803285dbf5), (typeof(Building_CryptosleepCasket), "TryAcceptThing", 0xdad6757ac2459edc), (typeof(RoomGenUtility), "SpawnCryptoCasket", 0x7817ae79d21a8ac5), (typeof(ThingSetMaker_MapGen_AncientPodContents), "Generate", 0xc6780aa44e4fada0)
        };
        static MethodBase M(Type t, string n) => AccessTools.GetDeclaredMethods(t).FirstOrDefault(m => m.Name == n && !m.IsGenericMethodDefinition && (t != typeof(ThingSetMaker_MapGen_AncientPodContents) || m.GetParameters().Length == 2));
        static MethodBase Inner(Type t, string of) { var n = t.GetNestedTypes(BindingFlags.NonPublic).FirstOrDefault(x => x.Name.StartsWith("<" + of + ">d__")); return n == null ? null : AccessTools.Method(n, "MoveNext"); }
        // Always on, also while the optimizations are switched off: a save may have rows in it.
        public static void Install()
        {
            if (status != "not started") return; var h = new Harmony("wevegone.toplaid.sleepers"); HarmonyMethod P(string n) => new HarmonyMethod(typeof(Sleepers), n) { priority = Priority.First }; Type C = typeof(Building_Casket), A = typeof(Building_AncientCryptosleepCasket), Y = typeof(Building_CryptosleepCasket); void Must(bool ok, string what) { if (!ok) throw new Exception(what + " is different in this version of the game"); }
            try
            {
                // reading, saving and waking up come first: they work also when the rest doesn't
                h.Patch(M(A, "ExposeData"), postfix: P(nameof(Exposed))); h.Patch(AccessTools.Method(typeof(UniqueIDsManager), nameof(UniqueIDsManager.GetNextThingID)), prefix: P(nameof(NextNumber))); h.Patch(AccessTools.Method(typeof(PawnNameDatabaseSolid), nameof(PawnNameDatabaseSolid.GetListForGender)), prefix: P(nameof(ReadyNames)));
                h.Patch(AccessTools.Method(typeof(PawnGenerator), "GenerateRandomAge"), transpiler: P(nameof(Born)));
                h.Patch(AccessTools.Method(typeof(MemoryUtility), nameof(MemoryUtility.ClearAllMapsAndWorld)), postfix: P(nameof(Forget))); h.Patch(AccessTools.Method(typeof(Game), nameof(Game.LoadGame)), postfix: P(nameof(Loaded)));
                Must(swapped == 2, "the calendar age"); foreach (var (t, n, s) in of) { var m = M(t, n); Must(m != null && PawnTick.Shape(m) == s, t.Name + "." + n); }
                h.Patch(M(C, "get_HasAnyContents"), postfix: P(nameof(AnyContents))); h.Patch(M(C, "get_ContainedThing"), prefix: P(nameof(Needed))); h.Patch(M(C, "get_SearchableContents"), prefix: P(nameof(Needed))); h.Patch(M(C, "Accepts"), prefix: P(nameof(NoRoom))); h.Patch(M(C, "ClaimableBy"), prefix: P(nameof(NotClaimable))); h.Patch(M(C, "GetInspectString"), prefix: P(nameof(Told)));
                h.Patch(M(C, "Destroy"), prefix: P(nameof(Broken))); h.Patch(M(A, "EjectContents"), prefix: P(nameof(Opened))); h.Patch(M(A, "PreApplyDamage"), prefix: P(nameof(Hit))); h.Patch(AccessTools.Method(typeof(MapDeiniter), nameof(MapDeiniter.Deinit)), prefix: P(nameof(MapGone)));
                foreach (var (t, n, how, times) in new[] { (C, "GetGizmos", nameof(Buttons), 1), (Y, "GetGizmos", nameof(Counted), 2), (Y, "GetFloatMenuOptions", nameof(Counted), 1) }) { var m = Inner(t, n); Must(m != null, t.Name + "." + n); swapped = 0; h.Patch(m, transpiler: P(how)); Must(swapped == times, t.Name + "." + n); }
                answers = true; status = "on";
            }
            catch (Exception e) { status = "off: " + (e.InnerException ?? e).Message; Log.Warning("[Gone to Plaid] People asleep in caskets are made with the map, as the game does it: " + status); }
        }
    }
}
