using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Verse;
using Verse.AI;
using Res = Verse.AI.ReservationManager.Reservation;

namespace GoneToPlaid
{
    // Reservation checks. Each map keeps every reservation (by every pawn, for every thing and cell) in one list, and
    // every check ("can this pawn reserve this cell?", "who reserved this?") reads the whole list, comparing each entry's
    // target with the one asked about. A recording of a large colony (1000x1000 map,
    // 653 pawns) spent 40 s of 5 minutes there: Pick Up And Haul asks once per stockpile cell when it plans a haul and
    // reserves every item and cell it plans, and the implant reload search asks once per ammo item.
    // Now each map also keeps the same entries grouped by target, in list order, and these checks read only the group
    // for the target they ask about. Every check below starts its loop by skipping entries for other targets and does
    // nothing else with them, so it sees exactly the entries it acted on before, in the same order, and gives the same
    // answer. A method is changed only after its code is checked to have that shape; any that doesn't (after a game
    // update or another mod's change) is left as it is. The groups are brought up to date whenever the list has
    // changed (new entries at the end are just added; anything else regroups everything). Off the game's main thread,
    // or while a save is loading or saving, the checks read the list itself as before.
    public static class ReservationIndex
    {
        public static readonly List<string> patched = new List<string>();
        public static readonly List<string> skipped = new List<string>();
        public static long hits, regroups, appended, direct, taken;

        static readonly FieldInfo fRes = AccessTools.Field(typeof(ReservationManager), "reservations");
        static readonly MethodInfo mTarget = AccessTools.PropertyGetter(typeof(Res), nameof(Res.Target));
        static readonly MethodInfo mEq = AccessTools.Method(typeof(LocalTargetInfo), "op_Equality", new[] { typeof(LocalTargetInfo), typeof(LocalTargetInfo) });
        static readonly MethodInfo mNe = AccessTools.Method(typeof(LocalTargetInfo), "op_Inequality", new[] { typeof(LocalTargetInfo), typeof(LocalTargetInfo) });
        static readonly MethodInfo mItem = AccessTools.PropertyGetter(typeof(List<Res>), "Item");
        static readonly MethodInfo mCount = AccessTools.PropertyGetter(typeof(List<Res>), "Count");
        static readonly MethodInfo mFor = AccessTools.Method(typeof(ReservationIndex), nameof(ForTarget));
        static readonly AccessTools.FieldRef<ReservationManager, List<Res>> listOf = fRes == null ? null : AccessTools.FieldRefAccess<ReservationManager, List<Res>>(fRes);
        static readonly AccessTools.FieldRef<List<Res>, int> versionOf = AccessTools.FieldRefAccess<List<Res>, int>("_version");

        // methods that change the list, save/load it or only draw debug text: never touched
        static readonly HashSet<string> leave = new HashSet<string> { "Reserve", "Release", "ReleaseAllForTarget", "ReleaseClaimedBy", "ReleaseAllClaimedBy",
            "ExposeData", "DebugString", "DebugDrawReservations", "LogCouldNotReserveError", "get_ReservationsReadOnly", ".ctor" };

        static bool Ready() => fRes != null && mTarget != null && mEq != null && mNe != null && mItem != null && mCount != null && listOf != null && versionOf != null;

        // Patched one method at a time, after the rest of this mod, so a method Harmony can't rewrite is only left as
        // it is and nothing else is affected.
        internal static void Apply(Harmony h)
        {
            lock (patched) patched.Clear();
            skipped.Clear();
            if (!Ready()) { skipped.Add("all (the game's reservation code looks different than expected)"); return; }
            var transpiler = new HarmonyMethod(AccessTools.Method(typeof(ReservationIndex), nameof(Transpiler))) { priority = Priority.Last };
            foreach (var m in Candidates())
            {
                try { h.Patch(m, transpiler: transpiler); }
                catch (Exception e)
                {
                    lock (patched) patched.Remove(Describe(m));
                    skipped.Add(Describe(m) + " (could not be patched: " + (e.InnerException ?? e).GetType().Name + ")");
                }
            }
        }

        static IEnumerable<MethodBase> Candidates()
        {
            foreach (var m in typeof(ReservationManager).GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                if (leave.Contains(m.Name) || m.IsAbstract) continue;
                // Harmony can't rewrite methods with Nullable<> arguments on this runtime (seen offline); don't try
                if (m.GetParameters().Any(p => p.ParameterType.IsGenericType && p.ParameterType.GetGenericTypeDefinition() == typeof(Nullable<>)))
                { skipped.Add(Describe(m) + " (optional-target version, not changed)"); continue; }
                List<CodeInstruction> code;
                try { code = PatchProcessor.GetOriginalInstructions(m); } catch { continue; }
                if (!code.Any(c => c.opcode == OpCodes.Ldfld && Equals(c.operand, fRes))) continue;
                if (Plan(code, m, out _, out string why) == null) { skipped.Add(Describe(m) + " (" + why + ")"); continue; }
                yield return m;
            }
        }

        // after every other mod's change to these methods, so the shape check sees the code as it will run
        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
        {
            var code = instructions.ToList();
            var sites = Plan(code, __originalMethod, out var arg, out string why);
            if (sites == null)
            {
                lock (skipped) skipped.Add(Describe(__originalMethod) + " (" + why + ")");
                return instructions;
            }
            // ldarg.0  ldfld reservations   ->   ldarg.0  ldarg <target>  call ForTarget
            for (int k = sites.Count - 1; k >= 0; k--)
            {
                int i = sites[k];
                var load = new CodeInstruction(arg.opcode, arg.operand);
                load.labels.AddRange(code[i].labels);
                load.blocks.AddRange(code[i].blocks);
                code[i] = load;
                code.Insert(i + 1, new CodeInstruction(OpCodes.Call, mFor));
            }
            lock (patched) patched.Add(Describe(__originalMethod));
            return code;
        }

        static string Describe(MethodBase m) => m.Name + "(" + string.Join(", ", m.GetParameters().Select(p => p.ParameterType.Name)) + ")";

        // The positions of "ldfld reservations" to replace, or null if the method isn't the expected shape:
        // every read of the list is "ldarg.0 ldfld reservations" followed by ".Count" or "ldloc i .get_Item"; every
        // entry fetched is compared at once with the same LocalTargetInfo argument (== then brfalse, or != then brtrue)
        // and that branch goes straight to "i++"; the argument is never assigned; and the method calls nothing that
        // changes reservations.
        static List<int> Plan(List<CodeInstruction> code, MethodBase m, out CodeInstruction arg, out string why)
        {
            arg = null; why = null;
            var ps = m.GetParameters();
            int argIndex = -1;
            var sites = new List<int>();
            for (int i = 0; i < code.Count; i++)
            {
                var c = code[i];
                if (c.operand is MethodInfo called && called.DeclaringType == typeof(ReservationManager) && leave.Contains(called.Name) && called.Name != "LogCouldNotReserveError")
                { why = "calls " + called.Name; return null; }
                if (!(c.opcode == OpCodes.Ldfld && Equals(c.operand, fRes))) continue;
                if (i == 0 || code[i - 1].opcode != OpCodes.Ldarg_0 || i + 1 >= code.Count) { why = "list read without this"; return null; }
                sites.Add(i);
                var next = code[i + 1];
                if (next.Calls(mCount)) continue;
                int loopLocal = LocalIndex(next, load: true);
                if (loopLocal < 0 || i + 2 >= code.Count || !code[i + 2].Calls(mItem)) { why = "list used other than Count or [i]"; return null; }
                int j = i + 3;
                if (j + 1 < code.Count && LocalIndex(code[j], load: false) is int s && s >= 0 && LocalIndex(code[j + 1], load: true) == s) j += 2;
                if (j + 3 >= code.Count || !code[j].Calls(mTarget)) { why = "entry not compared by target first"; return null; }
                int a = ArgIndex(code[j + 1]);
                int pi = a - 1;
                if (pi < 0 || pi >= ps.Length || ps[pi].ParameterType != typeof(LocalTargetInfo)) { why = "target compared with something other than an argument"; return null; }
                if (argIndex >= 0 && argIndex != a) { why = "more than one target"; return null; }
                argIndex = a; arg = code[j + 1];
                bool eq = code[j + 2].Calls(mEq), ne = code[j + 2].Calls(mNe);
                var br = code[j + 3];
                bool skipOnFalse = br.opcode == OpCodes.Brfalse || br.opcode == OpCodes.Brfalse_S;
                bool skipOnTrue = br.opcode == OpCodes.Brtrue || br.opcode == OpCodes.Brtrue_S;
                if (!((eq && skipOnFalse) || (ne && skipOnTrue)) || !(br.operand is Label lbl)) { why = "non-matching entries not skipped at once"; return null; }
                int t = code.FindIndex(x => x.labels.Contains(lbl));
                if (t < 0 || t + 3 >= code.Count || LocalIndex(code[t], load: true) != loopLocal || code[t + 1].opcode != OpCodes.Ldc_I4_1
                    || code[t + 2].opcode != OpCodes.Add || LocalIndex(code[t + 3], load: false) != loopLocal)
                { why = "skip does not go straight to the next entry"; return null; }
            }
            if (argIndex < 0 || sites.Count < 2) { why = "no loop over one target"; return null; }
            for (int i = 0; i < code.Count; i++)
            {
                var c = code[i];
                if (c.IsStarg() && ArgIndex(c) == argIndex) { why = "target argument assigned"; return null; }
                if ((c.opcode == OpCodes.Ldarga || c.opcode == OpCodes.Ldarga_S) && ArgIndex(c) == argIndex)
                {
                    // only to call one of its read-only properties
                    if (i + 1 >= code.Count || !(code[i + 1].operand is MethodInfo g) || g.DeclaringType != typeof(LocalTargetInfo) || !g.Name.StartsWith("get_"))
                    { why = "target argument passed by address"; return null; }
                }
            }
            return sites;
        }

        static int ArgIndex(CodeInstruction c)
        {
            if (c.opcode == OpCodes.Ldarg_0) return 0;
            if (c.opcode == OpCodes.Ldarg_1) return 1;
            if (c.opcode == OpCodes.Ldarg_2) return 2;
            if (c.opcode == OpCodes.Ldarg_3) return 3;
            if (c.opcode == OpCodes.Ldarg_S || c.opcode == OpCodes.Ldarg || c.opcode == OpCodes.Ldarga_S || c.opcode == OpCodes.Ldarga
                || c.opcode == OpCodes.Starg_S || c.opcode == OpCodes.Starg)
            {
                if (c.operand is ParameterInfo p) return p.Position + 1;
                try { return Convert.ToInt32(c.operand); } catch { return -1; }
            }
            return -1;
        }

        static int LocalIndex(CodeInstruction c, bool load)
        {
            if (load)
            {
                if (c.opcode == OpCodes.Ldloc_0) return 0;
                if (c.opcode == OpCodes.Ldloc_1) return 1;
                if (c.opcode == OpCodes.Ldloc_2) return 2;
                if (c.opcode == OpCodes.Ldloc_3) return 3;
                if (c.opcode != OpCodes.Ldloc_S && c.opcode != OpCodes.Ldloc) return -1;
            }
            else
            {
                if (c.opcode == OpCodes.Stloc_0) return 0;
                if (c.opcode == OpCodes.Stloc_1) return 1;
                if (c.opcode == OpCodes.Stloc_2) return 2;
                if (c.opcode == OpCodes.Stloc_3) return 3;
                if (c.opcode != OpCodes.Stloc_S && c.opcode != OpCodes.Stloc) return -1;
            }
            if (c.operand is LocalBuilder lb) return lb.LocalIndex;
            try { return Convert.ToInt32(c.operand); } catch { return -1; }
        }

        // ---- the groups ----

        static readonly ConditionalWeakTable<ReservationManager, Groups> all = new ConditionalWeakTable<ReservationManager, Groups>();
        static ReservationManager lastManager;
        internal static void Forget() { lastManager = null; lastGroups = null; }
        static Groups lastGroups;

        public static List<Res> ForTarget(ReservationManager rm, LocalTargetInfo target)
        {
            var list = listOf(rm);
            var s = PlaidMod.Settings;
            if (list == null || (s != null && !s.speedReservations) || Scribe.mode != LoadSaveMode.Inactive
                || System.Threading.Thread.CurrentThread.ManagedThreadId != SpeedCaches.mainThread)
            { direct++; return list; }
            Groups g;
            if (ReferenceEquals(rm, lastManager)) g = lastGroups;
            else { g = all.GetValue(rm, _ => new Groups()); lastManager = rm; lastGroups = g; }
            g.Sync(list);
            hits++;
            return g.Of(target);
        }

        // a target the way LocalTargetInfo's == sees it: the same thing, or (with no thing) the same valid cell, or
        // (no thing, no valid cell) all alike
        readonly struct Key
        {
            public readonly Thing thing; public readonly IntVec3 cell; public readonly byte kind;
            public Key(LocalTargetInfo t)
            {
                thing = t.Thing;
                if (thing != null) { kind = 1; cell = default; }
                else { cell = t.Cell; kind = cell.IsValid ? (byte)2 : (byte)0; if (kind == 0) cell = default; }
            }
        }

        sealed class KeyComparer : IEqualityComparer<Key>
        {
            public bool Equals(Key a, Key b) => a.kind == b.kind && (a.kind == 1 ? ReferenceEquals(a.thing, b.thing) : a.kind != 2 || a.cell == b.cell);
            public int GetHashCode(Key k) => k.kind == 1 ? RuntimeHelpers.GetHashCode(k.thing) : k.kind == 2 ? k.cell.GetHashCode() : 0;
        }

        static readonly List<Res> none = new List<Res>();

        sealed class Groups
        {
            List<Res> source;
            int version, count;
            Res[] seen = new Res[64]; Key[] keys = new Key[64];
            readonly Dictionary<Key, List<Res>> byTarget = new Dictionary<Key, List<Res>>(new KeyComparer());
            readonly Stack<List<Res>> spare = new Stack<List<Res>>();

            public List<Res> Of(LocalTargetInfo t) => byTarget.TryGetValue(new Key(t), out var l) ? l : none;

            public void Sync(List<Res> list)
            {
                int v = versionOf(list);
                if (ReferenceEquals(list, source) && v == version) return;
                int n = list.Count;
                bool grew = ReferenceEquals(list, source) && n > count;
                if (grew)
                    for (int i = 0; i < count; i++)
                        if (!ReferenceEquals(list[i], seen[i])) { grew = false; break; }
                if (grew) { for (int i = count; i < n; i++) Add(list[i], i); appended++; }
                else if (ReferenceEquals(list, source) && Part(list, n)) { taken++; }
                else
                {
                    foreach (var l in byTarget.Values) { l.Clear(); spare.Push(l); }
                    byTarget.Clear();
                    for (int i = 0; i < n; i++) Add(list[i], i);
                    regroups++;
                }
                source = list; version = v; count = n;
            }

            // some entries were taken out (and maybe some added at the end): only their groups change. An entry is never used again for another target
            bool Part(List<Res> list, int n)
            {
                int j = 0; for (int i = 0; i < count; i++) if (j < n && ReferenceEquals(list[j], seen[i])) j++; if (count - j > 64) return false;   // so many that grouping anew is no slower
                j = 0; for (int i = 0; i < count; i++)
                {
                    var r = seen[i]; if (j < n && ReferenceEquals(list[j], r)) { if (i != j) { seen[j] = r; keys[j] = keys[i]; } j++; continue; }
                    if (byTarget.TryGetValue(keys[i], out var l)) { l.Remove(r); if (l.Count == 0) { byTarget.Remove(keys[i]); spare.Push(l); } }
                }
                for (int i = j; i < count; i++) { seen[i] = null; keys[i] = default; } for (int i = j; i < n; i++) Add(list[i], i); return true;
            }

            void Add(Res r, int i)
            {
                if (i >= seen.Length) { Array.Resize(ref seen, Math.Max(seen.Length * 2, i + 1)); Array.Resize(ref keys, seen.Length); }
                seen[i] = r;
                var k = keys[i] = new Key(r.Target);
                if (!byTarget.TryGetValue(k, out var l)) { l = spare.Count > 0 ? spare.Pop() : new List<Res>(2); byTarget[k] = l; }
                l.Add(r);
            }
        }

        public static string Summary() =>
            $"Reservation checks by target: {(patched.Count > 0 ? "on for " + string.Join(", ", patched.Select(p => p.Split('(')[0]).Distinct()) : "not applied")}"
            + (skipped.Count > 0 ? " (left as they are: " + string.Join("; ", skipped) + ")" : "")
            + $"; served {hits:N0}, regrouped {regroups:N0}, entries taken out {taken:N0} times, added to {appended:N0}, read the list directly {direct:N0}";
    }
}
