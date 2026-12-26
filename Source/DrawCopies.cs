using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HarmonyLib;
using Verse;

namespace GoneToPlaid
{
    // The engine keeps each frame's draw commands (about 200 bytes each, thousands of them) in one list.
    //  - For every small picture it paints in between (a portrait, a pawn's cached picture) it goes through the whole list for
    //    commands meant for that picture's layer; mostly there are none. Here the layers seen so far are remembered and only
    //    new commands are looked at; when none is for that layer, the search is left out.
    //  - At the end it sorts the list by moving the 200 bytes around. Here only the sort keys are looked at: when they are
    //    in order already, nothing is done, otherwise the keys are sorted and every command is moved once.
    // The engine's code is only changed where it looks as expected; otherwise it is left alone.
    public static class DrawCopies
    {
        public static long skippedCommands, alreadySorted;
        static readonly Type submission = Named.Type("Waylith.Rendering.MeshDrawSubmission");
        static readonly FieldInfo commandsField = submission == null ? null : AccessTools.Field(submission, "Commands"), rootField = submission == null ? null : AccessTools.Field(submission, "SyncRoot");
        static Type Item => commandsField != null && commandsField.FieldType.IsGenericType ? commandsField.FieldType.GetGenericArguments()[0] : null;
        static nint layerAt = -1, orderAt = -1, sequenceAt = -1; static Type layerType;
        static bool prepared, good;

        // where in one command the wanted fields lie
        internal static nint Offset(Type item, params FieldInfo[] path)
        {
            var d = new DynamicMethod("offset", typeof(nint), Type.EmptyTypes, typeof(DrawCopies).Module, true); var g = d.GetILGenerator(); var v = g.DeclareLocal(item); g.Emit(OpCodes.Ldloca, v); foreach (var f in path) g.Emit(OpCodes.Ldflda, f); g.Emit(OpCodes.Conv_I); g.Emit(OpCodes.Ldloca, v); g.Emit(OpCodes.Conv_I); g.Emit(OpCodes.Sub); g.Emit(OpCodes.Ret); return (nint)d.Invoke(null, null);
        }
        public static bool Ready()
        {
            if (prepared) return good; prepared = true;
            try
            {
                var item = Item; if (item == null || !item.IsValueType) return false; FieldInfo F(Type t, string n) => AccessTools.Field(t, "<" + n + ">k__BackingField"); var command = F(item, "Command"); var layer = command == null ? null : F(command.FieldType, "Layer"); var order = F(item, "Order"); var seq = F(item, "Sequence");
                if (layer == null || layer.FieldType != typeof(int) && layer.FieldType != typeof(uint) || order?.FieldType != typeof(long) || seq?.FieldType != typeof(long)) return false;
                layerAt = Offset(item, command, layer); orderAt = Offset(item, order); sequenceAt = Offset(item, seq); good = layerAt >= 0 && orderAt >= 0 && sequenceAt >= 0;
            }
            catch (Exception e) { Log.Message("[Gone to Plaid] The engine's draw list is left alone: " + e.Message); }
            return good;
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)] static ref TField At<T, TField>(ref T x, nint offset) => ref Unsafe.As<byte, TField>(ref Unsafe.AddByteOffset(ref Unsafe.As<T, byte>(ref x), offset));

        // ---------------- commands for one layer ----------------
        static int seenTo, seenKey = int.MinValue; static uint seen; static bool pass, sorts;
        delegate bool Asks(int mask); static Asks nothingFor;
        // no command so far for any of these layers? (Between two calls commands are only added, unless the list was emptied: then its change counter and length no longer fit together.)
        static bool NothingFor<T>(int mask)
        {
            if (!sorts || !(commandsField.GetValue(null) is List<T> l)) return false; int n = l.Count, key = ListVersion<T>.Of(l) - n; if (key != seenKey || n < seenTo) { seenKey = key; seenTo = 0; seen = 0; } else skippedCommands += seenTo;
            var s = CollectionsMarshal.AsSpan(l); for (int i = seenTo; i < n; i++) { uint layer = At<T, uint>(ref s[i], layerAt); if (layer < 32) seen |= 1u << (int)layer; } seenTo = n; return (seen & (uint)mask) == 0;
        }
        [HarmonyPatch]
        static class Patch_Copy
        {
            static MethodBase Target() => submission == null ? null : AccessTools.DeclaredMethod(submission, "CopyPendingCommands");
            static bool Prepare() { var m = Target(); if (!PlaidMod.Settings.speedListCopies || m == null || !Ready()) return false; var p = m.GetParameters(); if (p.Length != 2 || p[1].ParameterType != typeof(int) || !(rootField?.GetValue(null) is System.Threading.Lock)) return false; nothingFor = (Asks)AccessTools.Method(typeof(DrawCopies), nameof(NothingFor)).MakeGenericMethod(Item).CreateDelegate(typeof(Asks)); return true; }
            static MethodBase TargetMethod() => Target();
            static bool Prefix(MethodBase __originalMethod, int __1)
            {
                if (ListCopies.Off || pass) return true; bool none; lock ((System.Threading.Lock)rootField.GetValue(null)) none = nothingFor(__1); if (!none) return true; ListCopies.used[5]++;
                if (ListCopies.Verify) { pass = true; try { var to = (IList)Activator.CreateInstance(__originalMethod.GetParameters()[0].ParameterType); __originalMethod.Invoke(null, new object[] { to, __1 }); ListCopies.Judge(5, to.Count == 0, $"{to.Count} commands for layers {__1:x}"); } finally { pass = false; } }
                return false;
            }
        }

        // ---------------- sorting ----------------
        struct Key { public long order, sequence; public int from; }
        static Key[] keys = new Key[0];
        static int Compare(Key a, Key b) { int c = a.order.CompareTo(b.order); return c != 0 ? c : a.sequence.CompareTo(b.sequence); }
        static readonly Comparison<Key> compare = Compare;
        // the engine's order: by the first number, then by the second, which no two commands share: only one order is right
        public static void Sort<T>(Span<T> s, Comparison<T> theirs)
        {
            seenKey = int.MinValue;      // commands change places: the layers are looked at anew
            int n = s.Length; if (n < 2) return; if (ListCopies.Off || !good) { s.Sort(theirs); return; } ListCopies.used[6]++;
            bool sorted = true; long o = At<T, long>(ref s[0], orderAt), q = At<T, long>(ref s[0], sequenceAt); for (int i = 1; i < n; i++) { long o2 = At<T, long>(ref s[i], orderAt), q2 = At<T, long>(ref s[i], sequenceAt); if (o2 < o || o2 == o && q2 < q) { sorted = false; break; } o = o2; q = q2; }
            if (sorted) alreadySorted++;
            else
            {
                if (keys.Length < n) keys = new Key[n + n / 2]; var k = new Span<Key>(keys, 0, n); for (int i = 0; i < n; i++) k[i] = new Key { order = At<T, long>(ref s[i], orderAt), sequence = At<T, long>(ref s[i], sequenceAt), from = i }; k.Sort(compare);
                for (int i = 0; i < n; i++)
                {
                    if (k[i].from == i) continue; T first = s[i]; int to = i; while (true) { int from = k[to].from; k[to].from = to; if (from == i) { s[to] = first; break; } s[to] = s[from]; to = from; }
                }
            }
            if (ListCopies.Verify) { bool ok = true; for (int i = 1; ok && i < n; i++) ok = theirs(s[i - 1], s[i]) < 0; ListCopies.Judge(6, ok, "not in order"); }
        }
        [HarmonyPatch]
        static class Patch_Sort
        {
            static MethodBase Target() => submission == null ? null : AccessTools.DeclaredMethod(submission, "CaptureSnapshot");
            static bool IsSort(CodeInstruction c) => c.operand is MethodInfo m && m.IsGenericMethod && m.Name == "Sort" && m.DeclaringType == typeof(MemoryExtensions) && m.GetParameters().Length == 2 && m.GetGenericArguments() is var g && g.Length == 1 && g[0] == Item;
            static bool Prepare() => PlaidMod.Settings.speedListCopies && Target() != null && Ready();
            static MethodBase TargetMethod() => Target();
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
            {
                int n = 0; foreach (var c in code) { if (IsSort(c)) { c.opcode = OpCodes.Call; c.operand = AccessTools.Method(typeof(DrawCopies), nameof(Sort)).MakeGenericMethod(Item); n++; } yield return c; } sorts = n == 1;
                if (n != 1) Log.Message("[Gone to Plaid] The engine's sort of draw commands looks different; left as it is.");
            }
        }
    }
}
