using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace GoneToPlaid
{
    // Places where the game copies, sorts or shifts whole lists over and over to find out something that one look can tell.
    public static class ListCopies
    {
        public static bool Off;              // held off by the benchmark, to compare
        public static bool Verify;           // a test: every answer is compared with the game's own way
        public static readonly string[] names = { "mood added up in one go", "ingredients: kinds that never fit passed over", "leaving the map's list later, many at once", "the world looks at the map's owner only", "a thing leaves a long list", "draw commands copied for a small picture", "draw commands sorted" };
        public static readonly long[] used = new long[7], compared = new long[7], wrong = new long[7]; public static string firstWrong = "";
        internal static void Judge(int k, bool ok, string what) { compared[k]++; if (ok) return; wrong[k]++; if (firstWrong == "") firstWrong = names[k] + ": " + what; if (wrong[k] <= 5) Log.Warning("[Gone to Plaid] " + names[k] + " differed from the game: " + what); }
        public static void Forget() { Array.Clear(used); Array.Clear(compared); Array.Clear(wrong); firstWrong = ""; IngredientKinds.skipped = IngredientKinds.regions = IngredientKinds.written = IngredientKinds.looked = LaterRemovals.flushes = LaterRemovals.full = LaterRemovals.back = DrawCopies.skippedCommands = DrawCopies.alreadySorted = 0; }
        public static string Report()
        {
            var sb = new System.Text.StringBuilder("      LISTS NO LONGER COPIED" + (Off ? " (held off in this run)" : "") + "\n");
            for (int i = 0; i < names.Length; i++) sb.AppendLine($"        {names[i],-46} {used[i],12:N0} times" + (compared[i] > 0 ? $", compared with the game {compared[i]:N0} times, wrong {wrong[i]}" : ""));
            sb.AppendLine($"        ingredients: {IngredientKinds.skipped:N0} things passed over by their kind in {IngredientKinds.looked:N0} regions, {IngredientKinds.regions:N0} of them whole, kinds written anew {IngredientKinds.written:N0} times; the map's list tidied {LaterRemovals.flushes:N0} times ({LaterRemovals.full:N0} because many had left), {LaterRemovals.back:N0} came back before; {DrawCopies.skippedCommands:N0} draw commands not looked at again; already in order {DrawCopies.alreadySorted:N0} times of {used[6]:N0}");
            if (firstWrong != "") sb.AppendLine("        first wrong: " + firstWrong); return sb.ToString();
        }

        // another mod may change one of the methods a shortcut leaves out: then the game's way is used. Looked at anew with each game.
        static int gameNo = 1; public static void NewGame() { gameNo++; IngredientKinds.Forget(); LaterRemovals.Tidy(); }
        public sealed class Guard { readonly Func<IEnumerable<MethodBase>> which; int seen; bool ok; public Guard(Func<IEnumerable<MethodBase>> w) { which = w; } public bool Free { get { if (seen != gameNo) { bool r = false; try { r = !which().Any(m => m == null || Optimizations.OthersPatch(m)); } catch { } ok = r; seen = gameNo; } return ok; } } }

        // first place of t in the list, or -1; compares addresses only, doesn't open the things
        static int First(List<Thing> l, Thing t) { var s = CollectionsMarshal.AsSpan(l); for (int i = 0; i < s.Length; i++) if (ReferenceEquals(s[i], t)) return i; return -1; }
        public static bool RemoveLong(List<Thing> l, Thing t)
        {
            if (Off || t == null) return l.Remove(t); int i = First(l, t); if (i < 0) return l.Remove(t); used[4]++; if (Verify) { int g = l.IndexOf(t); Judge(4, g == i, $"{t} at {i}, the game {g}"); } l.RemoveAt(i); return true;
        }
        static readonly MethodInfo remove = AccessTools.Method(typeof(List<Thing>), nameof(List<Thing>.Remove));
        internal static IEnumerable<CodeInstruction> Swap(IEnumerable<CodeInstruction> code, string where, int expect, params (MethodInfo from, string to)[] swaps)
        {
            int n = 0; foreach (var c in code) { foreach (var (from, to) in swaps) if (c.Calls(from)) { c.opcode = OpCodes.Call; c.operand = AccessTools.Method(typeof(ListCopies), to); n++; break; } yield return c; }
            if (n != expect) Log.Warning("[Gone to Plaid] " + where + " looks different in this game version (" + n + " of " + expect + " places found).");
        }

        [HarmonyPatch(typeof(DynamicDrawManager), nameof(DynamicDrawManager.DeRegisterDrawable))]
        static class Patch_Drawn { static bool Prepare() => PlaidMod.Settings.speedListCopies; static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code) => Swap(code, "DynamicDrawManager.DeRegisterDrawable", 1, (remove, nameof(RemoveLong))); }
        [HarmonyPatch(typeof(TickList), nameof(TickList.Tick))]
        static class Patch_Ticked { static bool Prepare() => PlaidMod.Settings.speedListCopies; static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code) => Swap(code, "TickList.Tick", 1, (remove, nameof(RemoveLong))); }
    }

    // ------------------------------------------------------------------------------------------------------------
    // A pawn's mood is the sum over groups of like thoughts. The game collects all thoughts to find the groups, then collects
    // all of them again for every group and takes out the ones that belong to another. Here they are collected once, and
    // each group adds up its own: the same thoughts in the same order, so the same sum to the last digit.
    [HarmonyPatch(typeof(ThoughtHandler), nameof(ThoughtHandler.TotalMoodOffset))]
    public static class MoodInOneGo
    {
        static bool Prepare() => PlaidMod.Settings.speedListCopies;
        [ThreadStatic] static List<Thought> all; [ThreadStatic] static bool pass, busy;
        static readonly ListCopies.Guard guard = new ListCopies.Guard(() => new[] { "GetAllMoodThoughts", "GetMoodThoughts", "MoodOffsetOfGroup", "GetDistinctMoodThoughtGroups" }.Select(n => (MethodBase)AccessTools.DeclaredMethod(typeof(ThoughtHandler), n)));

        [HarmonyPriority(Priority.Last)]
        static bool Prefix(ThoughtHandler __instance, ref float __result)
        {
            if (ListCopies.Off || pass || busy || !guard.Free) return true;
            busy = true;
            try
            {
                var l = all ??= new List<Thought>(); __instance.GetAllMoodThoughts(l); int n = l.Count; float sum = 0f;
                for (int i = 0; i < n; i++)
                {
                    // the game goes through them from the end and drops each one that an earlier one groups with
                    var mine = l[i]; bool earlier = false; for (int j = 0; j < i; j++) if (l[j].GroupsWith(mine)) { earlier = true; break; } if (earlier) continue;
                    float total = 0f, weight = 1f, weights = 0f; int count = 0;
                    for (int k = 0; k < n; k++) { var t = l[k]; if (!t.GroupsWith(mine)) continue; total += t.MoodOffset(); weights += weight; weight *= t.def.stackedEffectMultiplier; count++; }
                    sum += count == 0 ? 0f : total / count * weights;
                }
                l.Clear(); __result = sum;
            }
            finally { busy = false; }
            ListCopies.used[0]++;
            if (ListCopies.Verify) { pass = true; try { float g = __instance.TotalMoodOffset(); ListCopies.Judge(0, g.Equals(__result), $"{__instance.pawn}: {__result:R}, the game {g:R}"); } finally { pass = false; } }
            return false;
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // Looking for a bill's ingredients, the game opens every item on the way (thousands per search, most of them not at hand in
    // the processor) only to find that the bill can't use its kind. Here each region's items have their kinds side by side, two bytes
    // each, written anew when the region's list has changed. Whether the bill can use a kind at all is found out once per
    // search; only items of the kinds that can fit are handed to the game's own checks, in the same order.
    [HarmonyPatch]
    public static class IngredientKinds
    {
        static bool Prepare() => PlaidMod.Settings.speedListCopies && Target() != null;
        static MethodBase Target() => typeof(WorkGiver_DoBill).GetNestedTypes(AccessTools.all).SelectMany(t => t.GetMethods(AccessTools.allDeclared)).FirstOrDefault(m => m.Name.Contains("<TryFindBestIngredientsHelper>") && m.ReturnType == typeof(bool) && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == typeof(Region) && PatchProcessor.GetOriginalInstructions(m).Any(c => c.LoadsField(AccessTools.Field(typeof(WorkGiver_DoBill), "processedThings"))));
        static MethodBase TargetMethod() => Target();
        static readonly AccessTools.FieldRef<ThingFilter, bool> onlySpecial = AccessTools.FieldRefAccess<ThingFilter, bool>("onlySpecialFilters");
        static readonly ListCopies.Guard guard = new ListCopies.Guard(() => new MethodBase[] { AccessTools.DeclaredMethod(typeof(WorkGiver_DoBill), "IsUsableIngredient"), AccessTools.DeclaredMethod(typeof(ThingFilter), "Allows", new[] { typeof(Thing) }), AccessTools.DeclaredMethod(typeof(ThingFilter), "Allows", new[] { typeof(ThingDef) }), AccessTools.DeclaredMethod(typeof(Bill), "IsFixedOrAllowedIngredient", new[] { typeof(Thing) }) });
        static object search; static Bill bill; static int[] verdict = new int[0]; static int stamp; static readonly Dictionary<MethodInfo, FieldInfo> billField = new Dictionary<MethodInfo, FieldInfo>(); static readonly Dictionary<Type, bool> plain = new Dictionary<Type, bool>(); static ThingDef[] defOf = new ThingDef[0];
        public static long skipped, regions, written, looked;
        public static void Forget() { search = null; bill = null; few.Clear(); seenKinds.Clear(); seenAt = new bool[0]; want = 0; wantFor = wantSeen = -1; RegionItems.Forget(); }
        // the kinds of items that ever lay in a region that was looked at; for a search the bits of those the bill may be able to use
        static readonly List<int> seenKinds = new List<int>(); static bool[] seenAt = new bool[0]; static ulong want; static int wantFor = -1, wantSeen = -1, walked;
        internal static void Seen(int q) { if (q >= seenAt.Length) Array.Resize(ref seenAt, Math.Max(q + 64, seenAt.Length * 2)); if (seenAt[q]) return; seenAt[q] = true; seenKinds.Add(q); }
        // true: nothing in this region can be used (told from the region's number alone)
        public static bool Nothing(Region r, Predicate<Thing> v)
        {
            if (ListCopies.Off || !MapWork.Has(MapWork.Bills) || r == null || v == null) return false; if (!ReferenceEquals(v, search)) Start(v); if (bill == null) return false; if (++walked < 6) return false;      // (a short search is over before this pays)
            if (!RegionItems.Get(r.id, out ulong k)) { RegionItems.looked++; return false; } if (wantFor != stamp || wantSeen != seenKinds.Count) { ulong w = 0; for (int i = 0; i < seenKinds.Count; i++) if (!Never(seenKinds[i])) w |= RegionItems.Bit(seenKinds[i]); want = w; wantFor = stamp; wantSeen = seenKinds.Count; }
            if ((k & want) != 0) { RegionItems.looked++; return false; } RegionItems.passed++;
            if (RegionItems.Verify) { RegionItems.checkedN++; var l = r.ListerThings.ThingsMatching(ThingRequest.ForGroup(ThingRequestGroup.HaulableEver)); for (int i = 0; i < l.Count; i++) if (v(l[i])) { if (RegionItems.wrong++ < 3) RegionItems.Wrong += $" {l[i]} in region {r.id} (kind known {l[i].def.index < seenAt.Length && seenAt[l[i].def.index]}, never {Never(l[i].def.index)}, in the region's number {(k & RegionItems.Bit(l[i].def.index)) != 0}, wanted {(want & RegionItems.Bit(l[i].def.index)) != 0});"; return false; } } return true;
        }

        // the kinds of the items of one region's list, in the list's order
        sealed class Kinds { public ushort[] of = Array.Empty<ushort>(); public ushort[] each = new ushort[8]; public int count = -1, version, kinds; }
        static readonly System.Runtime.CompilerServices.ConditionalWeakTable<List<Thing>, Kinds> table = new System.Runtime.CompilerServices.ConditionalWeakTable<List<Thing>, Kinds>();
        static Kinds KindsOf(List<Thing> l)
        {
            int n = l.Count, v = ListVersion<Thing>.Of(l); if (table.TryGetValue(l, out var k)) { if (k.count == n && k.version == v) return k; } else table.Add(l, k = new Kinds()); written++; if (k.of.Length < n) k.of = new ushort[n + n / 4 + 4]; int d = 0;
            for (int i = 0; i < n; i++) { ushort q = l[i].def.index; k.of[i] = q; int e = 0; while (e < d && k.each[e] != q) e++; if (e == d) { if (d == k.each.Length) Array.Resize(ref k.each, d * 2); k.each[d++] = q; } }
            k.kinds = d; k.count = n; k.version = v; return k;
        }

        static void Start(Delegate v)
        {
            search = v; bill = null; walked = 0; wantFor = -1; if (v == null || !guard.Free || !UnityData.IsInMainThread) return; var m = v.Method;
            if (!billField.TryGetValue(m, out var f)) billField[m] = f = m.Name.StartsWith("<TryFindBestBillIngredients>") ? m.DeclaringType.GetFields(AccessTools.all).FirstOrDefault(x => x.FieldType == typeof(Bill)) : null;
            if (f == null || !(f.GetValue(v.Target) is Bill b) || b.recipe?.fixedIngredientFilter == null || b.ingredientFilter == null) return;
            if (!plain.TryGetValue(b.GetType(), out bool p)) plain[b.GetType()] = p = AccessTools.Method(b.GetType(), "IsFixedOrAllowedIngredient", new[] { typeof(Thing) })?.DeclaringType == typeof(Bill); if (!p) return;
            foreach (var i in b.recipe.ingredients) if (i.filter == null || i.filter.GetType() != typeof(ThingFilter)) return; if (b.recipe.fixedIngredientFilter.GetType() != typeof(ThingFilter) || b.ingredientFilter.GetType() != typeof(ThingFilter)) return;
            var all = DefDatabase<ThingDef>.AllDefsListForReading; if (defOf.Length == 0 || verdict.Length < all.Count + 1) { int max = 0; foreach (var d in all) max = Math.Max(max, d.index); max = Math.Max(max, all.Count); defOf = new ThingDef[max + 1]; foreach (var d in all) defOf[d.index] = d; verdict = new int[max + 1]; stamp = 0; }
            stamp += 2; if (stamp > int.MaxValue - 4) { Array.Clear(verdict); stamp = 2; } bill = b; ListCopies.used[1]++;
        }
        static bool Maybe(ThingFilter f, ThingDef d) => f.Allows(d) || onlySpecial(f);
        // true: nothing of this kind can be used by the bill (what the bill's own check says no to for the kind alone)
        static bool Never(int i)
        {
            if (i >= verdict.Length) return false; int v = verdict[i]; if (v >= stamp) return v == stamp + 1; var d = defOf[i]; if (d == null) return false;
            bool never; if (typeof(MinifiedThing).IsAssignableFrom(d.thingClass)) never = false;
            else { bool some = false, fix = false; var l = bill.recipe.ingredients; for (int k = 0; k < l.Count; k++) if (Maybe(l[k].filter, d)) { some = true; if (l[k].IsFixedIngredient) fix = true; } never = !some || !fix && !(Maybe(bill.recipe.fixedIngredientFilter, d) && Maybe(bill.ingredientFilter, d)); }
            verdict[i] = never ? stamp + 1 : stamp; return never;
        }
        static readonly List<Thing> few = new List<Thing>();
        // the items of this region that can fit, in the same order
        public static List<Thing> Narrow(List<Thing> l, Predicate<Thing> v, Region r)
        {
            if (ListCopies.Off) return l; if (l.Count < 4) { if (r != null) { ulong q = 0; for (int i = 0; i < l.Count; i++) { int d = l[i].def.index; Seen(d); q |= RegionItems.Bit(d); } RegionItems.Put(r.id, q); } return l; }
            if (!ReferenceEquals(v, search)) Start(v); if (bill == null) return l; var k = KindsOf(l); looked++; if (r != null) { ulong q = 0; for (int e = 0; e < k.kinds; e++) { Seen(k.each[e]); q |= RegionItems.Bit(k.each[e]); } RegionItems.Put(r.id, q); }
            bool all = true, any = false; for (int e = 0; e < k.kinds; e++) if (Never(k.each[e])) all = false; else any = true; if (all) return l;
            few.Clear(); if (any) { var of = new ReadOnlySpan<ushort>(k.of, 0, k.count); for (int i = 0; i < of.Length; i++) if (!Never(of[i])) few.Add(l[i]); } else regions++; skipped += l.Count - few.Count;
            if (ListCopies.Verify) { int at = 0; for (int i = 0; i < l.Count; i++) if (at < few.Count && ReferenceEquals(few[at], l[i])) at++; else ListCopies.Judge(1, !v(l[i]), $"{l[i]} can be used after all"); ListCopies.Judge(1, at == few.Count, "another order"); } return few;
        }

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code, MethodBase __originalMethod, ILGenerator generator)
        {
            var list = code.ToList(); var asks = __originalMethod.DeclaringType.GetFields(AccessTools.all).FirstOrDefault(f => f.Name.Contains("thingValidator")); var matching = AccessTools.Method(typeof(ListerThings), nameof(ListerThings.ThingsMatching)); int a = list.FindIndex(c => c.Calls(matching));
            if (asks == null || asks.FieldType != typeof(Predicate<Thing>) || a < 0) { Log.Warning("[Gone to Plaid] The search for ingredients looks different in this game version; left unchanged."); return list; }
            list.InsertRange(a + 1, new[] { new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldfld, asks), new CodeInstruction(OpCodes.Ldarg_1), new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(IngredientKinds), nameof(Narrow))) });
            // when nothing in the region can be used, go on right after the loop over its things
            int e = list.FindLastIndex(c => c.blocks.Any(b => b.blockType == ExceptionBlockType.EndExceptionBlock)); if (e < 0 || e + 1 >= list.Count || list[0].blocks.Count > 0) return list; var after = generator.DefineLabel(); list[e + 1].labels.Add(after);
            var first = new CodeInstruction(OpCodes.Ldarg_1) { labels = list[0].labels.ToList() }; list[0].labels.Clear(); list.InsertRange(0, new[] { first, new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldfld, asks), new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(IngredientKinds), nameof(Nothing))), new CodeInstruction(OpCodes.Brtrue, after) }); return list;
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // The map keeps one list of everything on it (half a million entries on a big map). Each thing that leaves is looked up in
    // it and everything behind it moves up by one. Here the things that left are noted and taken out together, up to 256 at
    // once, or at once when anyone looks at the list: every method of the game and of other mods that touches it tidies it first.
    public static class LaterRemovals
    {
        // (closing the gaps means going through the whole list once: 129 ms for the 28 million things of a 7000 x 7000 map, every 5 to 6 seconds. So the longer the list, the more removals wait for it: one for every 2,048 things, 13,700 there.)
        const int Many = 256, Big = 4096; public static long flushes, full, back; static ThingOwner<Thing> owner; static readonly HashSet<Thing> gone = new HashSet<Thing>(); static List<Thing> shadow;
        static readonly AccessTools.FieldRef<ThingOwner<Thing>, List<Thing>> inner = AccessTools.FieldRefAccess<ThingOwner<Thing>, List<Thing>>("innerList");
        public static bool Ready; internal static List<Thing> Inner(ThingOwner<Thing> o) => inner(o);

        internal static bool Note(ThingOwner o, Thing t, Action<ThingOwner, Thing> notifyRemoved)
        {
            if (!Ready || ListCopies.Off || t == null || o.Count < Big || t.holdingOwner != o || Current.ProgramState != ProgramState.Playing || !UnityData.IsInMainThread || !(o is ThingOwner<Thing> list) || !(o.Owner is Map m) || !ReferenceEquals(m.spawnedThings, o)) return false;
            if (!ReferenceEquals(owner, list)) { Tidy(); owner = list; } if (ListCopies.Verify && gone.Count == 0) shadow = new List<Thing>(inner(list)); if (shadow != null) { int i = shadow.LastIndexOf(t); if (i >= 0) shadow.RemoveAt(i); }
            if (gone.Count == 0 && shadow == null && OneMove.Take(inner(list), t)) { t.holdingOwner = null; ListCopies.used[2]++; notifyRemoved(o, t); return true; }
            t.holdingOwner = null; gone.Add(t); ListCopies.used[2]++; notifyRemoved(o, t); if (gone.Count >= Math.Max(Many, o.Count >> 11)) { full++; Tidy(); } return true;
        }
        public static void Tidy()
        {
            if (gone.Count == 0) { owner = null; return; } var o = owner; owner = null;
            try { if (o != null) { var l = inner(o); MapGenBulkDespawn.RemovePending(l, gone, _ => 0); flushes++; if (shadow != null) { bool ok = shadow.Count == l.Count; for (int i = 0; ok && i < l.Count; i++) ok = ReferenceEquals(l[i], shadow[i]); ListCopies.Judge(2, ok, $"{l.Count} things, the game {shadow.Count}"); } } }
            catch (Exception e) { Ready = false; Log.Error("[Gone to Plaid] Tidying the map's list of things failed; from here on each thing is taken out at once: " + e); }
            finally { gone.Clear(); shadow = null; }
        }
        static void Before() { if (gone.Count > 0) Tidy(); }
        // a thing that comes back while it is still in the list (put down again after it was carried): first out, then in again at the end, as in the game
        static void Coming(Thing __instance)
        {
            if (gone.Count == 0) return; if (shadow != null) { Tidy(); return; } if (!gone.Contains(__instance)) return;
            var l = owner == null ? null : inner(owner); int i = l == null ? -1 : MapGenBulkDespawn.Find(l, __instance); if (i < 0) { Tidy(); return; } l.RemoveAt(i); gone.Remove(__instance); back++;
        }
        // Every tick each place on the world asks everything it holds, its map too, for its list, and when the list turns out to belong to a map it is left alone. So the map's list can stay as it is here.
        public static ThingOwner HeldBy(IThingHolder h) { if (h is Map m && h.GetType() == typeof(Map)) { ListCopies.used[3]++; return m.spawnedThings; } return h.GetDirectlyHeldThings(); }
        static IEnumerable<CodeInstruction> OwnerOnly(IEnumerable<CodeInstruction> code)
        {
            var list = code.ToList(); var held = AccessTools.Method(typeof(IThingHolder), nameof(IThingHolder.GetDirectlyHeldThings)); int a = list.FindIndex(c => c.Calls(held)), b = list.FindIndex(c => c.opcode == OpCodes.Isinst && Equals(c.operand, typeof(Map)));
            if (a < 0 || b < a || list.Count(c => c.Calls(held)) != 1) Ready = false; else { list[a].opcode = OpCodes.Call; list[a].operand = AccessTools.Method(typeof(LaterRemovals), nameof(HeldBy)); patched = true; } return list;
        }
        static bool patched;

        public static void Install(Harmony h)
        {
            Ready = false; if (!PlaidMod.Settings.speedListCopies) return; var skip = new[] { AccessTools.Method(typeof(Thing), nameof(Thing.SpawnSetup)), AccessTools.Method(typeof(Thing), nameof(Thing.DeSpawn)), AccessTools.Method(typeof(Map), nameof(Map.ConstructComponents)) };
            var before = new HarmonyMethod(typeof(LaterRemovals), nameof(Before)) { priority = Priority.First }; bool sawGetter = false;
            foreach (var m in CodeScan.Users(CodeScan.Spawned)) { if (skip.Contains(m)) continue; if (m.Name == nameof(Map.GetDirectlyHeldThings)) sawGetter = true; h.Patch(m, prefix: before); }
            h.Patch(AccessTools.Method(typeof(Game), nameof(Game.DeinitAndRemoveMap)), prefix: before); h.Patch(AccessTools.Method(typeof(GameDataSaveLoader), nameof(GameDataSaveLoader.SaveGame)), prefix: before);
            h.Patch(AccessTools.Method(typeof(Thing), nameof(Thing.SpawnSetup)), prefix: new HarmonyMethod(typeof(LaterRemovals), nameof(Coming)) { priority = Priority.First }); patched = false; h.Patch(AccessTools.Method(typeof(WorldObject), nameof(WorldObject.DoTick)), transpiler: new HarmonyMethod(typeof(LaterRemovals), nameof(OwnerOnly))); Ready = sawGetter && patched;
        }
    }
}
