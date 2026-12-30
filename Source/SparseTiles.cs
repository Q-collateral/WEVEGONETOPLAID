using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Verse;

namespace GoneToPlaid
{
    // Yes-or-no lists of a very big map (home area, allowed zones, pollution, gas under the ground ...) and what lies deep in the ground.
    // Each area is a list with a byte for every tile: 26 MB each on a map with 27 million tiles, 13 of them from the start, and nearly all of it says "no". What lies deep is two more lists with 2 bytes a tile.
    // Here they are kept in pieces of 4,096 tiles, and a piece is only there if something is in it. The list of the game is replaced by a very short one that holds a number: which of the lists here it stands for.
    // Everybody asks through the same functions of the game as before. Maps below 4 million tiles keep the game's lists. Saves are the same, letter for letter.
    public static class SparseTiles
    {
        const int MarkB = 11, MarkU = 5; const ushort M1 = 0xA5C3, M2 = 0x3C5A;       // (no map is 11 or 5 tiles long)
        abstract class Kept { public int n; public abstract long Bytes { get; } }
        sealed class Bits : Kept
        {
            public readonly ulong[][] page; public Bits(int n) { this.n = n; page = new ulong[(n + 4095) >> 12][]; }
            public bool Get(int i) { if ((uint)i >= (uint)n) throw new IndexOutOfRangeException(); var p = page[i >> 12]; return p != null && (p[i >> 6 & 63] >> i & 1) != 0; }
            public void Set(int i, bool v) { if ((uint)i >= (uint)n) throw new IndexOutOfRangeException(); ref var p = ref page[i >> 12]; if (p == null) { if (!v) return; p = new ulong[64]; } if (v) p[i >> 6 & 63] |= 1UL << i; else p[i >> 6 & 63] &= ~(1UL << i); }
            public int Next(int i) { while (i < n) { var p = page[i >> 12]; if (p == null) { i = (i | 4095) + 1; continue; } ulong w = p[i >> 6 & 63] >> (i & 63); if (w != 0) { i += BitOperations.TrailingZeroCount(w); return i < n ? i : n; } i = (i | 63) + 1; } return n; }
            public override long Bytes => page.Length * 8L + page.Count(p => p != null) * 536L;
        }
        sealed class Numbers : Kept
        {
            readonly ushort[][] page; public Numbers(int n) { this.n = n; page = new ushort[(n + 4095) >> 12][]; } public ushort Get(int i) { if ((uint)i >= (uint)n) throw new IndexOutOfRangeException(); var p = page[i >> 12]; return p == null ? (ushort)0 : p[i & 4095]; } public void Set(int i, ushort v) { if ((uint)i >= (uint)n) throw new IndexOutOfRangeException(); ref var p = ref page[i >> 12]; if (p == null) { if (v == 0) return; p = new ushort[4096]; } p[i & 4095] = v; } public override long Bytes => page.Length * 8L + page.Count(p => p != null) * 8216L;
        }
        // which number stands for which list; a number is free again when nobody has the short list any more
        static Kept[] all = new Kept[64]; static readonly Stack<int> free = new Stack<int>(); static int used = 1; static readonly object gate = new object(); static readonly ConditionalWeakTable<Array, Owner> owners = new ConditionalWeakTable<Array, Owner>(); public static long made;
        sealed class Owner { public int id; ~Owner() { lock (gate) { all[id] = null; free.Push(id); } } }
        static int Put(Kept k) { lock (gate) { int i = free.Count > 0 ? free.Pop() : used++; if (i >= all.Length) Array.Resize(ref all, all.Length * 2); all[i] = k; made++; return i; } }
        static unsafe int Id(bool[] a) { fixed (bool* p = a) { var b = (byte*)p; return b[0] == 0xA5 && b[1] == 0xC3 && b[2] == 0x3C && b[3] == 0x5A ? *(int*)(b + 4) : -1; } }
        static unsafe bool[] Mark(Bits k) { int id = Put(k); var a = new bool[MarkB]; fixed (bool* p = a) { var b = (byte*)p; b[0] = 0xA5; b[1] = 0xC3; b[2] = 0x3C; b[3] = 0x5A; *(int*)(b + 4) = id; } owners.Add(a, new Owner { id = id }); return a; }
        static ushort[] Mark(Numbers k) { int id = Put(k); var a = new ushort[MarkU] { M1, M2, (ushort)id, (ushort)(id >> 16), M1 }; owners.Add(a, new Owner { id = id }); return a; }
        static Bits Of(bool[] a) { int i = a.Length == MarkB ? Id(a) : -1; return i > 0 ? all[i] as Bits : null; } static Numbers Of(ushort[] a) => a.Length == MarkU && a[0] == M1 && a[1] == M2 && a[4] == M1 ? all[a[2] | a[3] << 16] as Numbers : null;
        public static bool IsShort(bool[] a) => a != null && Of(a) != null;

        // what the game's functions call instead of looking into the list
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static bool GetB(bool[] a, int i) => a.Length != MarkB ? a[i] : GetB_(a, i); static bool GetB_(bool[] a, int i) { var b = Of(a); return b == null ? a[i] : b.Get(i); }
        public static void SetB(bool[] a, int i, bool v) { var b = a.Length == MarkB ? Of(a) : null; if (b == null) a[i] = v; else b.Set(i, v); }
        public static int LenB(bool[] a) { var b = a.Length == MarkB ? Of(a) : null; return b == null ? a.Length : b.n; }
        public static ushort GetU(ushort[] a, int i) { var b = a.Length == MarkU ? Of(a) : null; return b == null ? a[i] : b.Get(i); }
        public static void SetU(ushort[] a, int i, ushort v) { var b = a.Length == MarkU ? Of(a) : null; if (b == null) a[i] = v; else b.Set(i, v); }
        public static int LenU(ushort[] a) { var b = a.Length == MarkU ? Of(a) : null; return b == null ? a.Length : b.n; }
        public static bool[] MakeB(int n) => n < TileNumbers.Big || !On ? new bool[n] : Mark(new Bits(n)); public static ushort[] MakeU(int n) => n < TileNumbers.Big || !On ? new ushort[n] : Mark(new Numbers(n));
        public static void Wipe(Array a, int from, int n) { if (a is bool[] b && Of(b) is { } k) Array.Clear(k.page, 0, k.page.Length); else Array.Clear(a, from, n); }
        // the game's form in a save: eight tiles in a byte, the first one lowest
        public static void Look(ref bool[] a, int n, string label)
        {
            bool saving = Scribe.mode == LoadSaveMode.Saving; var k = saving && a != null ? Of(a) : null; if (k == null && (saving || n < TileNumbers.Big || !On)) { DataExposeUtility.LookBoolArray(ref a, n, label); return; }
            byte[] b = null; if (saving) { if (k.n != n) { Log.ErrorOnce("Bool array length mismatch for " + label, 74135877); n = k.n; } b = new byte[(n + 7) / 8]; for (int p = 0; p < k.page.Length; p++) if (k.page[p] is { } w) Buffer.BlockCopy(w, 0, b, p * 512, Math.Min(512, b.Length - p * 512)); }
            DataExposeUtility.LookByteArray(ref b, label); if (Scribe.mode != LoadSaveMode.LoadingVars) return; var g = new Bits(n); if (b != null && b.Length != (n + 7) / 8) { for (int i = 0, at = 0, bit = 1; i < n && at < b.Length; i++) { if ((b[at] & bit) != 0) g.Set(i, true); bit *= 2; if (bit > 32) { bit = 1; at++; } } } else if (b != null) for (int p = 0; p < g.page.Length; p++) { int at = p * 512, m = Math.Min(512, b.Length - at); if (m <= 0 || b.AsSpan(at, m).IndexOfAnyExcept((byte)0) < 0) continue; var w = new ulong[64]; Buffer.BlockCopy(b, at, w, 0, m); if (p == g.page.Length - 1 && (n & 4095) != 0) for (int i = n & 4095; i < 4096; i++) w[i >> 6] &= ~(1UL << i); g.page[p] = w; } a = Mark(g);
        }
        // the tiles that say yes, one after the other: pieces without any are passed by
        static bool Cells(BoolGrid __instance, ref IEnumerable<IntVec3> __result) { if (__instance.arr == null || __instance.arr.Length != MarkB || Of(__instance.arr) is not { } k) return true; __result = Yes(__instance); return false; }
        static IEnumerable<IntVec3> Yes(BoolGrid g)
        {
            if (g.trueCountInt == 0) yield break; int given = 0; bool may = g.minPossibleTrueIndexDirty; int i = g.minPossibleTrueIndexDirty ? 0 : g.minPossibleTrueIndexCached; if (i < 0) throw new IndexOutOfRangeException();
            for (; ; i++) { var k = Of(g.arr); if (k == null) { if (i >= g.arr.Length) yield break; if (!g.arr[i]) continue; } else { i = k.Next(i); if (i >= k.n) yield break; } if (may && g.minPossibleTrueIndexDirty) { may = false; g.minPossibleTrueIndexDirty = false; g.minPossibleTrueIndexCached = i; } yield return CellIndicesUtility.IndexToCell(i, g.width); if (++given >= g.trueCountInt) yield break; }
        }
        static bool Turn(BoolGrid __instance) { var g = __instance; if (g.arr == null || Of(g.arr) is not { } k) return true; for (int p = 0; p < k.page.Length; p++) { var w = k.page[p] ??= new ulong[64]; bool any = false; for (int q = 0; q < 64; q++) { w[q] = ~w[q]; int left = k.n - (p << 12) - (q << 6); if (left < 64) w[q] &= left <= 0 ? 0 : (1UL << left) - 1; any |= w[q] != 0; } if (!any) k.page[p] = null; } g.trueCountInt = k.n - g.trueCountInt; g.minPossibleTrueIndexDirty = true; return false; }

        // ---------------------------------------------------------------- the functions that look into one of these lists
        public static bool On; static bool isIn; public static string Said = ""; static readonly FieldInfo[] fields = { AccessTools.Field(typeof(BoolGrid), "arr"), AccessTools.Field(typeof(DeepResourceGrid), "defGrid"), AccessTools.Field(typeof(DeepResourceGrid), "countGrid") }; public static List<MethodBase> Who = new List<MethodBase>();
        static readonly HashSet<string> looked = new HashSet<string> { "CombatExtended.ShellingUtility::GetRandomImpectCell", "VHelixienGasE.Helper::ReRollDeposit" };
        static bool Uses(MethodBase m) { if (m.GetMethodBody() == null) return false; foreach (var c in PatchProcessor.ReadMethodBody(m)) if (c.Value is FieldInfo f && Array.IndexOf(fields, f) >= 0) return true; return false; }
        static IEnumerable<MethodBase> InGame() { foreach (var t in new[] { typeof(BoolGrid), typeof(DeepResourceGrid) }) foreach (var k in TileNumbers.Inside(t)) if (!k.ContainsGenericParameters) foreach (var m in TileNumbers.Bodies(k)) if (Uses(m)) yield return m; }
        public static void Early() { foreach (var m in InGame()) KeptApart.Mark(m); KeptApart.Mark(AccessTools.PropertyGetter(typeof(BoolGrid), "ActiveCells")); }
        internal static void PutIn(Harmony h)
        {
            if (!On || isIn) return; isIn = true; var put = new List<MethodBase>(); try
            {
                var others = TileNumbers.InMods(fields); foreach (var m in others) if (!looked.Contains(TileNumbers.Name(m))) throw new Exception(TileNumbers.Name(m) + " looks into them as well"); Who = InGame().Concat(others).ToList();
                foreach (var m in Who) Change(PatchProcessor.GetOriginalInstructions(m), m); foreach (var m in Who) { h.Patch(m, transpiler: new HarmonyMethod(typeof(SparseTiles), nameof(Swap)) { priority = Priority.Last }); put.Add(m); }
                h.Patch(AccessTools.PropertyGetter(typeof(BoolGrid), "ActiveCells"), prefix: new HarmonyMethod(typeof(SparseTiles), nameof(Cells))); h.Patch(AccessTools.Method(typeof(BoolGrid), "Invert"), prefix: new HarmonyMethod(typeof(SparseTiles), nameof(Turn))); Said = Who.Count + " functions ask here";
            }
            catch (Exception e) { On = false; foreach (var m in put) try { h.Unpatch(m, AccessTools.Method(typeof(SparseTiles), nameof(Swap))); } catch { } Said = "the game's lists: " + (e.InnerException ?? e).Message; Log.Message("[Gone to Plaid] Areas of very big maps stay as the game keeps them: " + Said); }
        }
        static IEnumerable<CodeInstruction> Swap(IEnumerable<CodeInstruction> code, MethodBase __originalMethod) => Change(code, __originalMethod);
        static List<CodeInstruction> Change(IEnumerable<CodeInstruction> code, MethodBase who)
        {
            var l = code.ToList(); int n = 0; void To(CodeInstruction c, string name) { c.opcode = OpCodes.Call; c.operand = AccessTools.Method(typeof(SparseTiles), name); n++; } bool b = l.Any(c => Equals(c.operand, fields[0])); if (b && l.Any(c => Equals(c.operand, fields[1]))) throw new Exception(TileNumbers.Name(who) + ": two kinds of lists");
            for (int i = 0; i < l.Count; i++)
            {
                var c = l[i]; var op = c.opcode; if (op == OpCodes.Ldelem_U1 && b) To(c, nameof(GetB)); else if (op == OpCodes.Stelem_I1 && b) To(c, nameof(SetB)); else if (op == OpCodes.Ldelem_U2 && !b) To(c, nameof(GetU)); else if (op == OpCodes.Stelem_I2 && !b) To(c, nameof(SetU)); else if (op == OpCodes.Ldlen) To(c, b ? nameof(LenB) : nameof(LenU));
                else if (op == OpCodes.Newarr && i + 1 < l.Count && l[i + 1].opcode == OpCodes.Stfld && l[i + 1].operand is FieldInfo f && Array.IndexOf(fields, f) >= 0) To(c, b ? nameof(MakeB) : nameof(MakeU)); else if (c.operand is MethodInfo { Name: "Clear" } m && m.DeclaringType == typeof(Array)) To(c, nameof(Wipe)); else if (c.operand is MethodInfo { Name: "LookBoolArray" }) To(c, nameof(Look)); else if (op == OpCodes.Ldflda && Equals(c.operand, fields[0]) && who.Name != "ExposeData" || op == OpCodes.Ldelema) throw new Exception(TileNumbers.Name(who) + ": its list is given away");
            }
            return l;
        }
        static readonly AccessTools.FieldRef<Area, BoolGrid> inner = AccessTools.FieldRefAccess<Area, BoolGrid>("innerGrid"); static readonly AccessTools.FieldRef<DeepResourceGrid, ushort[]> deepDef = AccessTools.FieldRefAccess<DeepResourceGrid, ushort[]>("defGrid"), deepCount = AccessTools.FieldRefAccess<DeepResourceGrid, ushort[]>("countGrid");
        // this mod is switched off while a big map is there: its lists are the game's own again
        internal static void GiveBack()
        {
            isIn = false; var seen = new HashSet<object>(ReferenceEqualityComparer.Instance); void One(BoolGrid g) { if (g?.arr == null || !seen.Add(g) || Of(g.arr) is not { } k) return; var a = new bool[k.n]; for (int i = k.Next(0); i < k.n; i = k.Next(i + 1)) a[i] = true; g.arr = a; }
            foreach (var m in Verse.Find.Maps ?? new List<Map>()) try { foreach (var a in m.areaManager.AllAreas) One(inner(a)); One(m.pollutionGrid?.grid); foreach (var c in m.components) foreach (var f in AccessTools.GetDeclaredFields(c.GetType())) if (!f.IsStatic && f.FieldType == typeof(BoolGrid)) One((BoolGrid)f.GetValue(c)); var d = m.deepResourceGrid; ushort[] Whole(ushort[] s) { if (Of(s) is not { } k) return s; var a = new ushort[k.n]; for (int i = 0; i < a.Length; i++) a[i] = k.Get(i); return a; } deepDef(d) = Whole(deepDef(d)); deepCount(d) = Whole(deepCount(d)); } catch (Exception e) { Log.Error("[Gone to Plaid] The areas of the map couldn't be given back: " + e); }
        }
        public static string Report() { if (made == 0) return ""; lock (gate) { var l = all.Where(k => k != null).ToList(); return l.Count == 0 ? "" : $"areas and what lies deep, only where there is something: {l.Count} lists, {l.Sum(k => k.Bytes) / 1048576.0:N1} MB instead of {l.Sum(k => (long)k.n * (k is Bits ? 1 : 2)) / 1048576:N0}. {Said}"; } }
    }
}
