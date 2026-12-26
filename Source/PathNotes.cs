using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;
using LudeonTK;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Verse;

namespace GoneToPlaid
{
    // The path search's notes. While it looks for a path the game keeps a note for every tile of the map (20 bytes) and wipes them all before each
    // path: 20 MB on a 1000 x 1000 map, and 3 MB more for what doors and other pawns cost. Most paths only write to a few hundred tiles. Here
    // it is remembered which pieces of 64 tiles were written to, and only those are wiped before the next path. The search itself is the game's.
    public static unsafe class PathNotes
    {
        public static bool On; public static string Problem = ""; public static int Changed;
        sealed class Notes { public int len; public ulong[] mark; public int[] used; public int n; }
        static readonly ConcurrentDictionary<IntPtr, Notes> all = new ConcurrentDictionary<IntPtr, Notes>(); [ThreadStatic] static Notes nodes, costs, blocks;
        public static long wipes, whole, pieces, tiles, tested, wrong;
        public static void Forget() => all.Clear();
        // this memory is new or gone: what was written there before doesn't count any more
        public static void Drop(IntPtr p) => all.TryRemove(p, out _);
        public static void Zero() { wipes = whole = pieces = tiles = tested = wrong = 0; }

        static Notes Wipe<T>(NativeArray<T> a) where T : unmanaged
        {
            if (!a.IsCreated || a.Length == 0) return null; var p = (IntPtr)a.GetUnsafePtr(); if (!On) { all.TryRemove(p, out _); NativeArrayUtility.Clear(a); return null; }
            int len = a.Length; long w = Interlocked.Increment(ref wipes); if (!all.TryGetValue(p, out var m) || m.len != len) { NativeArrayUtility.Clear(a); all[p] = m = new Notes { len = len, mark = new ulong[(len >> 12) + 1], used = new int[(len >> 6) + 1] }; Interlocked.Increment(ref whole); return m; }
            var q = (T*)p; for (int i = 0; i < m.n; i++) { int c = m.used[i], s = c << 6; new Span<T>(q + s, Math.Min(64, len - s)).Clear(); m.mark[c >> 6] = 0; } Interlocked.Add(ref pieces, m.n); m.n = 0;
            if ((w & 255) == 0) { Interlocked.Increment(ref tested); var bytes = new ReadOnlySpan<byte>(q, checked(len * sizeof(T))); if (bytes.IndexOfAnyExcept((byte)0) >= 0) { if (Interlocked.Increment(ref wrong) == 1) Problem = "notes of an earlier path were left behind"; NativeArrayUtility.Clear(a); } }
            return m;
        }
        static void Mark(Notes m, int i) { if (m == null) return; int c = i >> 6; ref ulong w = ref m.mark[c >> 6]; ulong b = 1UL << (c & 63); if ((w & b) != 0) return; w |= b; m.used[m.n++] = c; }
        public static void WipeNodes(NativeArray<PathFinderJob.CalcNode> a) => nodes = Wipe(a);
        public static void WipeCosts(NativeArray<ushort> a) => costs = Wipe(a);
        public static void WipeBlocks(NativeArray<bool> a) => blocks = Wipe(a);
        // every tile the search writes a note for is put in its queue right after
        public static void Queue(ref NativePriorityQueue<int, float, FloatMinComparer> q, int tile, float cost) { Mark(nodes, tile); q.Enqueue(tile, cost); }
        public static void SetCost(ref NativeArray<ushort> a, int i, ushort v) { Mark(costs, i); a[i] = v; }
        public static void SetBlock(ref NativeArray<bool> a, int i, bool v) { Mark(blocks, i); a[i] = v; }

        static IEnumerable<CodeInstruction> Swap(IEnumerable<CodeInstruction> code)
        {
            foreach (var c in code)
            {
                if ((c.opcode == OpCodes.Call || c.opcode == OpCodes.Callvirt) && c.operand is MethodInfo m)
                {
                    string to = null; if (m.Name == "Clear" && m.DeclaringType == typeof(NativeArrayUtility) && m.IsGenericMethod) { var t = m.GetGenericArguments()[0]; if (m.GetParameters()[0].ParameterType.GetGenericTypeDefinition() == typeof(NativeArray<>)) to = t == typeof(PathFinderJob.CalcNode) ? nameof(WipeNodes) : t == typeof(ushort) ? nameof(WipeCosts) : t == typeof(bool) ? nameof(WipeBlocks) : null; }
                    else if (m.Name == "Enqueue" && m.DeclaringType == typeof(NativePriorityQueue<int, float, FloatMinComparer>)) to = nameof(Queue); else if (m.Name == "set_Item" && m.DeclaringType == typeof(NativeArray<ushort>)) to = nameof(SetCost); else if (m.Name == "set_Item" && m.DeclaringType == typeof(NativeArray<bool>)) to = nameof(SetBlock);
                    if (to != null) { Changed++; yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(PathNotes), to)) { labels = c.labels, blocks = c.blocks }; continue; }
                }
                yield return c;
            }
        }
        static void Gone() => all.Clear();
        internal static void Install(Harmony h)
        {
            var s = new HarmonyMethod(typeof(PathNotes), nameof(Swap)); Changed = 0; h.Patch(AccessTools.Method(typeof(PathFinderJob), "Execute"), transpiler: s); int a = Changed; h.Patch(AccessTools.Method(typeof(PathFinderJob), "InitalizeSearch"), transpiler: s); int b = Changed - a; int c = 4; if (!PathSearch.DoorsReady) { h.Patch(AccessTools.Method(typeof(PathGridDoorsBlockedJob), "Execute"), transpiler: s); c = Changed - a - b; }      // (with PathSearch in place the job's writes already come here)
            h.Patch(AccessTools.Method(typeof(PathFinder), nameof(PathFinder.Dispose)), prefix: new HarmonyMethod(typeof(PathNotes), nameof(Gone))); if (a != 2 || b != 1 || c < 4) throw new Exception($"the path search looks different than expected ({a}, {b}, {c})"); Shape = $"{a}, {b}, {c}";
        }
        public static string Shape = "";
        public static string Report(long t) => $"path notes: wiped {wipes:N0} times ({wipes / (double)Math.Max(1, t):0.0} a tick), {whole} of them whole; {pieces * 64 / (double)Math.Max(1, wipes):N0} tiles each on average; looked through whole {tested:N0} times, something left behind {wrong}{(Problem == "" ? "" : "; PROBLEM: " + Problem)}";
    }
}
