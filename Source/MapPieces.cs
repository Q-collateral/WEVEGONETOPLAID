using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;
using Verse;

namespace GoneToPlaid
{
    // The map's pictures. The game cuts the map into squares of 17 x 17 tiles and draws up every one of them while loading (3,481 on a
    // 1000 x 1000 map), then keeps each in up to four copies for as long as the map is there: its own lists, the engine's readable arrays, the
    // engine's packed ones and those on the graphics card.
    //  - On demand: a square is drawn up when it comes into view (and those whose shadows reach into the view), by the same code in the same
    //    order. While nothing new comes into view, the squares around it are made ahead, a little each frame, nearest first, until Near of
    //    them are there: a map of up to 450 x 450 tiles is soon there as a whole, as in the base game. On a bigger one those far away and long
    //    out of view go again once there are more than Keep.
    //  - Shared between cores: ground, water, fog and wall shadows of the squares coming into view are worked out by all cores, and so is the
    //    packing for the engine. What prints things or asks for new materials stays on the main thread.
    //  - Memory: once a square hasn't changed for a few seconds, the game's lists and the engine's readable arrays let go of their room. The
    //    game empties those lists before it fills them again, and the engine reads its arrays back from the packed ones when they are asked for.
    // A square that is wanted anywhere else is made by the game itself, because it is only marked as changed.
    // How far a square reaches (things hang over its edge) is known once its things have been printed. Until then the game takes the reach of
    // its things from a field never filled, the map's corner at (0, 0): as soon as something changed in a square not made yet, it reached from
    // there to its place, and a look at that corner made hundreds of them in one picture. So a marked square starts with its own tiles.
    public static class MapPieces
    {
        public static int Near = 750, Keep = 900, Settled = 5000, Unseen = 30000; const double AheadMs = 1.5;
        static readonly AccessTools.FieldRef<MapDrawer, Section[,]> Sections = AccessTools.FieldRefAccess<MapDrawer, Section[,]>("sections");
        static readonly AccessTools.FieldRef<MapDrawer, Map> MapOf = AccessTools.FieldRefAccess<MapDrawer, Map>("map");
        static readonly AccessTools.FieldRef<Section, List<SectionLayer>> LayersIn = AccessTools.FieldRefAccess<Section, List<SectionLayer>>("layers"); static readonly AccessTools.FieldRef<Section, List<SectionLayer_Dynamic>> MovingIn = AccessTools.FieldRefAccess<Section, List<SectionLayer_Dynamic>>("dynamic");
        static readonly AccessTools.FieldRef<Section, bool> AnyDirty = AccessTools.FieldRefAccess<Section, bool>("anyLayerDirty");
        static readonly AccessTools.FieldRef<Section, CellRect> Bounds = AccessTools.FieldRefAccess<Section, CellRect>("bounds"); static readonly AccessTools.FieldRef<SectionLayer_Things, CellRect> Reaches = AccessTools.FieldRefAccess<SectionLayer_Things, CellRect>("bounds"); const int Over = 4;      // tiles a thing of a square not made yet may hang over its edge
        static readonly Func<MapDrawer, CellRect> View = AccessTools.MethodDelegate<Func<MapDrawer, CellRect>>(AccessTools.PropertyGetter(typeof(MapDrawer), "ViewRect"));
        static readonly AccessTools.FieldRef<int> SunFrame = AccessTools.StaticFieldRefAccess<int>(AccessTools.Field(Kind("SunShadows"), "frame"));
        static readonly Func<Map, CellRect, CellRect> SunView = AccessTools.MethodDelegate<Func<Map, CellRect, CellRect>>(AccessTools.Method(Kind("SunShadows"), "GetSunShadowsViewRect"));
        static Type Kind(string n) => Named.Type("Verse.SectionLayer_" + n);
        static readonly AccessTools.FieldRef<Mesh, bool> Dirty = AccessTools.FieldRefAccess<Mesh, bool>("_compatDirty"), Loaded = AccessTools.FieldRefAccess<Mesh, bool>("_compatCacheLoaded");
        static readonly Action<Mesh> Discard = AccessTools.MethodDelegate<Action<Mesh>>(AccessTools.Method(typeof(Mesh), "DiscardCompatCache")), Flush = AccessTools.MethodDelegate<Action<Mesh>>(AccessTools.Method(typeof(Mesh), "FlushCompat"));

        sealed class Of
        {
            public Section[,] s; public int nx, nz; public byte[] made; public int[] seen, loadedAt; public readonly List<int> list = new List<int>(); public int sweep, drop; public CellRect around; public int ring, reach, floor; public bool whole, floorsDone;
            public int At(int x, int z) => z * nx + x; public Section this[int i] => s[i % nx, i / nx];
        }
        static readonly ConditionalWeakTable<MapDrawer, Of> all = new ConditionalWeakTable<MapDrawer, Of>(); static readonly HashSet<Type> shared = new HashSet<Type>(); static bool looked;
        // ---------------- As above, So below II: its levels are one tall map ----------------
        // 1000 x 1000 with 16 levels is 55,700 squares. The game made all of them while loading (each with about 40 layers), though only the level looked at, and what is seen of the levels under it, is ever drawn: minutes of standing still, and more memory than the PC has.
        // That mod changes how squares are drawn, so most of this file stays out beside it. What works: a square is only marked while loading and gets its layers when it comes into view. The game's own code makes a marked square before it draws it, and that mod's code too; the
        // squares of the levels below are asked for in one place (ABStackedCull.Decide), there they get their layers. What this mod makes ahead is told to it (SectionChanged). Nothing is let go of here, because its pictures of overhanging things point at those of other squares.
        // It also keeps what it drew of the levels below, but only while nobody else has changed Section.DrawSection: so that stays untouched beside it.
        static readonly Type floors = Named.Type("AsAboveSoBelow.ABStackedCull"); static readonly Action<Section> floorsTold = Tell(); public const int QuietFrom = 1000; public static long quietMade;
        static Action<Section> Tell() { try { var m = AccessTools.Method(Named.Type("AsAboveSoBelow.ABStackedWaylith"), "SectionChanged"); return m == null ? null : AccessTools.MethodDelegate<Action<Section>>(m); } catch { return null; } }
        public static bool Quiet => floors != null && floorsTold != null && PlaidMod.Settings.speedMapPieces && MapWork.Parts != 0 && !MapWork.Has(MapWork.Pieces) && StepAside.OnlyFloors && ((PlaidMod.Settings?.partsOff ?? 0) & MapWork.Pieces) == 0;
        static bool Demand(Map m) => OnDemand ? !ModCompat.Small(m) : Quiet && m != null && (m.Size.x / Section.Size + 1) * (m.Size.z / Section.Size + 1) > QuietFrom;
        [HarmonyPatch]
        static class Patch_Floors
        {
            static MethodBase at; static bool Prepare() { if (!PlaidMod.Settings.speedMapPieces || floors == null) return false; at ??= AccessTools.Method(floors, "Decide"); return at != null && at.GetParameters().Length > 0 && at.GetParameters()[0].ParameterType == typeof(Section); }
            static MethodBase TargetMethod() => at; static void Prefix(Section __0) { if (__0 == null) return; if (Bare(__0)) Fill(__0); Looked(__0); }
        }

        public static bool OnDemand => MapWork.Has(MapWork.Pieces) && PlaidMod.Settings.speedMapPieces; public static bool LetGo => MapWork.Has(MapWork.PieceMemory) && PlaidMod.Settings.speedMapPieceMemory;
        public static bool Check; public static long compared, wrong; public static long later, now, ahead, past, again, dropped, small, jumps, notReady; public static double nowMs, worstMs, aheadMs, smallMs; public static int worstOf, most; static string problem = "";
        public static void Zero() { unneeded = asked = stays = empty = filled = asksSaved = missed = later = now = ahead = past = again = dropped = small = jumps = notReady = compared = wrong = 0; floorsAhead = 0; floorViews = 0; floorsDropped = layersDropped = 0; nowMs = worstMs = aheadMs = smallMs = 0; worstOf = most = 0; }
        static double Ms(long t0) => (Stopwatch.GetTimestamp() - t0) * 1e3 / Stopwatch.Frequency;

        static Of Get(MapDrawer d)
        {
            var s = Sections(d); if (s == null) return null; if (all.TryGetValue(d, out var o) && o.s == s) return o; if (o != null) all.Remove(d);
            int nx = s.GetLength(0), nz = s.GetLength(1); o = new Of { s = s, nx = nx, nz = nz, made = new byte[nx * nz], seen = new int[nx * nz], loadedAt = new int[nx * nz], around = new CellRect(-99, -99, 0, 0) };
            for (int i = 0; i < o.made.Length; i++) { var p = o[i]; if (p == null) return null; if (!AnyDirty(p)) { o.made[i] = 1; o.seen[i] = Environment.TickCount; o.list.Add(i); } }
            all.Add(d, o); looked = false; return o;
        }

        // ---------------- a square far from any view has no layers yet ----------------
        // The game gives every square its (up to 24) layers when the map is ready, each by asking the runtime for one by its type: 2.4 GB of new objects on a 7000 x 7000 map with its 170,000 squares, and 24 s of clean-ups. Here a square is only its place
        // until it comes near the view (or somebody asks for one of its layers); then the game's own constructor is run on it. A square let go of keeps its layers without pictures (one of them owns a material of the engine, and a new one each time would pile up).
        static readonly List<SectionLayer> None = new List<SectionLayer>(0); static readonly List<SectionLayer_Dynamic> NoneMoving = new List<SectionLayer_Dynamic>(0); public static long empty, filled, asksSaved, missed; static Action<Section, IntVec3, Map> build;
        static readonly AccessTools.FieldRef<Section, Map> MapIn = AccessTools.FieldRefAccess<Section, Map>("map");
        public static bool Bare(Section s) => ReferenceEquals(LayersIn(s), None);
        internal static Section New(IntVec3 at, Map map)
        {
            if (!Demand(map)) return new Section(at, map); if (build == null) { var m = new System.Reflection.Emit.DynamicMethod("plaid_section_again", typeof(void), new[] { typeof(Section), typeof(IntVec3), typeof(Map) }, typeof(MapPieces).Module, true); var g = m.GetILGenerator(); g.Emit(System.Reflection.Emit.OpCodes.Ldarg_0); g.Emit(System.Reflection.Emit.OpCodes.Ldarg_1); g.Emit(System.Reflection.Emit.OpCodes.Ldarg_2); g.Emit(System.Reflection.Emit.OpCodes.Call, AccessTools.Constructor(typeof(Section), new[] { typeof(IntVec3), typeof(Map) })); g.Emit(System.Reflection.Emit.OpCodes.Ret); build = (Action<Section, IntVec3, Map>)m.CreateDelegate(typeof(Action<Section, IntVec3, Map>)); }
            var s = (Section)RuntimeHelpers.GetUninitializedObject(typeof(Section)); s.botLeft = at * Section.Size; MapIn(s) = map; Empty(s); empty++; return s;
        }
        static void Empty(Section s) { LayersIn(s) = None; MovingIn(s) = NoneMoving; Bounds(s) = s.CellRect; AnyDirty(s) = true; }
        static void Fill(Section s)
        {
            ulong f = s.dirtyFlags; build(s, new IntVec3(s.botLeft.x / Section.Size, 0, s.botLeft.z / Section.Size), s.map); s.dirtyFlags = f; filled++; Marked(s);
        }
        static void Marked(Section s) { Bounds(s) = s.CellRect; bool any = false; foreach (var l in LayersIn(s)) { if (l is SectionLayer_Things t && Reaches(t) == default(CellRect)) Reaches(t) = s.CellRect; if (l.Visible) { l.Dirty = true; any = true; } } if (any) AnyDirty(s) = true; }
        public static List<SectionLayer> Layers(Section s) { var l = LayersIn(s); if (!ReferenceEquals(l, None)) return l; Fill(s); return LayersIn(s); }
        [HarmonyPatch]
        static class Patch_Layers
        {
            static bool Prepare() => PlaidMod.Settings.speedMapPieces;
            static IEnumerable<MethodBase> TargetMethods() { foreach (var n in new[] { floors != null ? nameof(Section.TryUpdate) : nameof(Section.DrawSection), nameof(Section.GetLayer), nameof(Section.RegenerateAllLayers), "RegenerateDirtyLayers", nameof(Section.TryUpdate) }.Distinct()) yield return AccessTools.Method(typeof(Section), n); }
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code) { var f = AccessTools.Field(typeof(Section), "layers"); var m = AccessTools.Method(typeof(MapPieces), nameof(Layers)); foreach (var c in code) { if (c.opcode == System.Reflection.Emit.OpCodes.Ldfld && Equals(c.operand, f)) { c.opcode = System.Reflection.Emit.OpCodes.Call; c.operand = m; } yield return c; } }
        }

        // ---------------- only the squares where something changed ----------------
        // Each picture the game asks every square of the map (twice) whether something changed in it: 314,000 questions a picture on a 7000 x 7000 map, 7.6 ms, because each square is an object of its own somewhere in memory.
        // Here "something changed" is one bit for each square, and the place of the bit is the place of the square: 21 KB for all 169,744 of them. Whoever marks a square sets its bit; each picture the whole map is gone through, 256 squares
        // at a time, and only the squares with a bit are asked, in the game's order. A bit goes out when its square is asked, and comes on again if it wasn't made anew after all (Unhurried), so none can be forgotten.
        sealed class Changes { public MapDrawer d; public int w, h; public ulong[] bits; }
        static readonly ConditionalWeakTable<MapDrawer, Changes> changedOf = new ConditionalWeakTable<MapDrawer, Changes>(); static Changes last;
        public static void Forget() { last = null; }
        static Changes ChangesOf(MapDrawer d)
        {
            var c = last; if (c != null && ReferenceEquals(c.d, d)) return c; var all = Sections(d); if (all == null) return null; c = changedOf.GetValue(d, x => { int w = all.GetLength(0), h = all.GetLength(1); return new Changes { d = x, w = w, h = h, bits = new ulong[((w * h + 63) >> 6) + Vector<ulong>.Count] }; });
            return last = c;
        }
        static void On(Changes c, Section s) { int i = s.botLeft.x / Section.Size * c.h + s.botLeft.z / Section.Size; ulong b = 1UL << (i & 63); ref ulong at = ref c.bits[i >> 6]; if ((System.Threading.Volatile.Read(ref at) & b) == 0) System.Threading.Interlocked.Or(ref at, b); }
        // (the mark first, then the bit: whoever goes through the bits puts the bit out first and then looks at the mark, so a change from another thread is seen now or in the next picture)
        // (a square without layers is made as a whole when it comes into view: nothing has to be remembered for it. In a blizzard that is nearly every mark: thousands of far squares in every picture)
        internal static void Flag(Section s, ulong f) { if (Bare(s)) { s.dirtyFlags = 0; unneeded++; return; } s.dirtyFlags = f; if (f != 0 && s.map?.mapDrawer is MapDrawer d && ChangesOf(d) is Changes c) On(c, s); }
        [HarmonyPatch]
        static class Patch_Flags
        {
            static bool Prepare() => PlaidMod.Settings.speedMapPieces;
            static IEnumerable<MethodBase> TargetMethods() { yield return AccessTools.Method(typeof(MapDrawer), nameof(MapDrawer.MapMeshDirty), new[] { typeof(IntVec3), typeof(ulong), typeof(bool), typeof(bool) }); yield return AccessTools.Method(typeof(MapDrawer), nameof(MapDrawer.WholeMapChanged)); }
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code) { var f = AccessTools.Field(typeof(Section), nameof(Section.dirtyFlags)); int n = 0; foreach (var c in code) { if (c.opcode == System.Reflection.Emit.OpCodes.Stfld && Equals(c.operand, f)) { c.opcode = System.Reflection.Emit.OpCodes.Call; c.operand = AccessTools.Method(typeof(MapPieces), nameof(Flag)); n++; } yield return c; } if (n == 0) flagged = false; }
        }
        static bool flagged = true;
        internal static bool OnlyChanged(MapDrawer d)
        {
            if (!OnDemand || problem != "" || !flagged || ModCompat.Small(MapOf(d))) return false; var all = Sections(d); if (all == null) return true; var c = ChangesOf(d); if (c == null) return false; var view = View(d); int h = c.h; var bits = c.bits;
            // The game itself marks squares in two places only, both set the bit. For code of another mod that writes the mark by itself the squares in view are asked directly as well: a few dozen, and only what is seen matters
            int x0 = Math.Max(0, view.minX) / Section.Size, x1 = Math.Min(c.w - 1, view.maxX / Section.Size), z0 = Math.Max(0, view.minZ) / Section.Size, z1 = Math.Min(h - 1, view.maxZ / Section.Size);
            for (int x = x0; x <= x1; x++) for (int z = z0; z <= z1; z++) { var s = all[x, z]; if (s != null && s.dirtyFlags != 0 && (bits[(x * h + z) >> 6] >> ((x * h + z) & 63) & 1) == 0) { On(c, s); missed++; } }
            int n = bits.Length - Vector<ulong>.Count; asksSaved += c.w * (long)h * 2;
            for (int w = Next(bits, 0, n); w < n; w = Next(bits, w + 1, n))
            {
                ulong left = System.Threading.Interlocked.And(ref bits[w], 0UL);
                for (; left != 0; left &= left - 1)
                {
                    int i = w << 6 | BitOperations.TrailingZeroCount(left); var s = all[i / h, i % h]; asked++; if (s == null || s.dirtyFlags == 0) continue; if (Bare(s) && !s.CellRect.Overlaps(view)) { s.dirtyFlags = 0; continue; } s.TryUpdate(view);
                    // Not made anew after all (left for a later picture at top speed, see Unhurried): it is asked again in the next one. Until 26 December such a square fell off the list, and a wall that had just been finished couldn't be seen for up to 1,200 pictures
                    if (s.dirtyFlags != 0) { stays++; On(c, s); }
                }
            }
            return true;
        }
        // the next 64 squares with a change among them, 256 (or as many as the processor takes) at a time; there is room for one more step behind the last ones
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        static int Next(ulong[] bits, int from, int n) { int k = from, step = Vector<ulong>.Count; for (; k < n && Vector.EqualsAll(new Vector<ulong>(bits, k), Vector<ulong>.Zero); k += step) ; for (; k < n && bits[k] == 0; k++) ; return Math.Min(k, n); }
        public static long stays, asked, unneeded;
        [HarmonyPatch(typeof(MapDrawer), nameof(MapDrawer.MapMeshDrawerUpdate_First))]
        static class Patch_Scan
        {
            static bool Prepare() => PlaidMod.Settings.speedMapPieces;
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code, System.Reflection.Emit.ILGenerator g)
            {
                var c = code.ToList(); var view = AccessTools.PropertyGetter(typeof(MapDrawer), "ViewRect"); int k = c.FindIndex(x => x.Calls(view)); if (k < 1 || c[k - 1].opcode != System.Reflection.Emit.OpCodes.Ldarg_0) { Log.Warning("[Gone to Plaid] the walk over the map's squares looks different; left as it is."); return c; }
                var on = g.DefineLabel(); var first = new CodeInstruction(System.Reflection.Emit.OpCodes.Ldarg_0); first.labels.AddRange(c[k - 1].labels); c[k - 1].labels.Clear(); c[k - 1].labels.Add(on);
                c.InsertRange(k - 1, new[] { first, CodeInstruction.Call(typeof(MapPieces), nameof(OnlyChanged)), new CodeInstruction(System.Reflection.Emit.OpCodes.Brfalse, on), new CodeInstruction(System.Reflection.Emit.OpCodes.Ret) }); return c;
            }
        }

        // ---------------- loading: every square is only marked ----------------
        internal static void Later(Section s)
        {
            if (!Demand(s.map)) { s.RegenerateAllLayers(); return; }
            if (!Bare(s)) Marked(s); later++; KeptDraws.Changed(s);
        }
        [HarmonyPatch(typeof(MapDrawer), nameof(MapDrawer.RegenerateEverythingNow))]
        static class Patch_Load
        {
            static bool Prepare() => PlaidMod.Settings.speedMapPieces;
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
            {
                var c = Crowd.Replace(code, "drawing up the map", (AccessTools.Method(typeof(Section), nameof(Section.RegenerateAllLayers)), new[] { CodeInstruction.Call(typeof(MapPieces), nameof(Later)) })); var made = AccessTools.Constructor(typeof(Section), new[] { typeof(IntVec3), typeof(Map) });
                foreach (var x in c) { if (x.opcode == System.Reflection.Emit.OpCodes.Newobj && Equals(x.operand, made)) { x.opcode = System.Reflection.Emit.OpCodes.Call; x.operand = AccessTools.Method(typeof(MapPieces), nameof(New)); } yield return x; }
            }
            static void Finalizer(MapDrawer __instance) { if (all.TryGetValue(__instance, out _)) all.Remove(__instance); }
        }

        // ---------------- each frame, before the game looks for changed squares ----------------
        [HarmonyPatch(typeof(MapDrawer), nameof(MapDrawer.MapMeshDrawerUpdate_First))]
        static class Patch_Frame
        {
            static bool Prepare() => PlaidMod.Settings.speedMapPieces || PlaidMod.Settings.speedMapPieceMemory;
            static void Prefix(MapDrawer __instance) { if (problem != "") return; try { Frame(__instance); } catch (Exception e) { problem = e.Message; MapWork.Fail("the map's pictures", e); } }
        }
        static readonly List<int> need = new List<int>(), few = new List<int>();
        static void Frame(MapDrawer d)
        {
            { long nowAt = Stopwatch.GetTimestamp(); if (lastFrame != 0) { double f = (nowAt - lastFrame) * 1e3 / Stopwatch.Frequency; if (f < 1000) frameMs += (f - frameMs) * 0.1; } lastFrame = nowAt; }
            bool demand = Demand(MapOf(d)), letGo = LetGo; if (!demand && !letGo || ModCompat.Small(MapOf(d))) return; var o = Get(d); if (o == null) return; var map = MapOf(d); int time = Environment.TickCount;
            var view = View(d); var sun = SunView(map, view); SunFrame() = -1;      // the game asks again when it draws, perhaps for a wider view
            int x0 = Math.Max(0, Math.Min(view.minX - Over, sun.minX)) / Section.Size, x1 = Math.Min(o.nx - 1, Math.Max(view.maxX + Over, sun.maxX) / Section.Size), z0 = Math.Max(0, Math.Min(view.minZ - Over, sun.minZ)) / Section.Size, z1 = Math.Min(o.nz - 1, Math.Max(view.maxZ + Over, sun.maxZ) / Section.Size);
            need.Clear(); for (int z = z0; z <= z1; z++) for (int x = x0; x <= x1; x++) { int i = o.At(x, z); o.seen[i] = time; if (AnyDirty(o.s[x, z])) { need.Add(i); if (o.made[i] != 0) again++; } else if (o.made[i] == 0) { Made(o, i); past++; } }
            // (a camera of another mod that follows something else than the player's view: what it sees is made as well)
            if (ModCompat.SecondView(out var far)) for (int z = Math.Max(0, far.minZ - 12) / Section.Size, z2 = Math.Min(o.nz - 1, (far.maxZ + 12) / Section.Size); z <= z2; z++) for (int x = Math.Max(0, far.minX - 12) / Section.Size, x2 = Math.Min(o.nx - 1, (far.maxX + 12) / Section.Size); x <= x2; x++) { int i = o.At(x, z); if (o.seen[i] == time && x >= x0 && x <= x1 && z >= z0 && z <= z1) continue; o.seen[i] = time; if (AnyDirty(o.s[x, z])) need.Add(i); }
            if (demand)
            {
                if (need.Count > 0)
                {
                    long t = Stopwatch.GetTimestamp(); Make(o, map, need, need.Count >= 3); double ms = Ms(t); now += need.Count; nowMs += ms; if (need.Count > 20) jumps++; if (ms > worstMs) { worstMs = ms; worstOf = need.Count; }
                    if (ms < 3) Ahead(o, map, x0, x1, z0, z1, time);      // (in a busy colony something changes in view in nearly every picture)
                }
                else Ahead(o, map, x0, x1, z0, z1, time);
                if (OnDemand && o.list.Count > Keep) Drop(o, x0, x1, z0, z1, time); else if (Quiet && o.list.Count > FloorsKeep) DropFloors(o, map, time);
            }
            else if (need.Count > 0) foreach (int i in need) Made(o, i);
            if (letGo) Sweep(o, time);
        }
        static void Made(Of o, int i) { o.loadedAt[i] = 0; if (o.made[i] != 0) return; o.made[i] = 1; o.list.Add(i); if (o.list.Count > most) most = o.list.Count; }

        // how many rings around the view fit into Near squares (or reach the ends of the map)
        static int Reach(Of o, int x0, int x1, int z0, int z1)
        {
            for (int r = 1; ; r++)
            {
                int w = Math.Min(o.nx - 1, x1 + r) - Math.Max(0, x0 - r) + 1, h = Math.Min(o.nz - 1, z1 + r) - Math.Max(0, z0 - r) + 1; if (w * h > Near) return Math.Max(1, r - 1); if (w == o.nx && h == o.nz) return r;
            }
        }
        // the squares around the view, ring by ring
        static void Ahead(Of o, Map map, int x0, int x1, int z0, int z1, int time)
        {
            var around = CellRect.FromLimits(x0, z0, x1, z1); if (around != o.around) { o.around = around; o.ring = 1; o.floor = 0; o.floorsDone = false; o.whole = false; o.reach = Reach(o, x0, x1, z0, z1); } if (o.whole) return;
            long t = Stopwatch.GetTimestamp(); if (!o.floorsDone && NextFloors(o, map, time, t, CellRect.FromLimits(x0 * Section.Size, z0 * Section.Size, x1 * Section.Size + Section.Size - 1, z1 * Section.Size + Section.Size - 1))) return; few.Clear(); int want = 1;
            while (true)
            {
                int r = o.ring; if (r > o.reach) { o.whole = true; return; }
                for (int z = z0 - r; z <= z1 + r; z++)
                {
                    if (z < 0 || z >= o.nz) continue; bool edge = z == z0 - r || z == z1 + r;
                    for (int x = x0 - r; x <= x1 + r; x += edge || r == 0 ? 1 : x1 - x0 + 2 * r)
                    {
                        if (x < 0 || x >= o.nx) continue; int i = o.At(x, z); if (o.made[i] != 0) continue; if (!AnyDirty(o.s[x, z])) { Made(o, i); past++; continue; }
                        few.Add(i); if (few.Count < want) continue; Make(o, map, few, false); foreach (int k in few) o.seen[k] = time; ahead += few.Count; few.Clear(); double ms = Ms(t); if (ms >= AheadMs) { aheadMs += ms; return; }
                    }
                }
                o.ring++;
            }
        }

        // As above, So below II: the same place one floor up and one floor down, before anything else. A change of floors asks for everything in view at once (126 squares, 0.3 to 1.1 s in one picture); made ahead, it only has to be drawn.
        // While the game runs slowly a picture takes 100 ms and more: a small part of that is given to it, so it is ready after seconds and not after a minute.
        static readonly int[] toFloor = { 1, -1 }; public static long floorsAhead; public static int floorViews; static long lastFrame; static double frameMs;
        static bool NextFloors(Of o, Map map, int time, long t, CellRect v)
        {
            if (!Quiet) { o.floorsDone = true; return false; } var p = Floors.Of(map); if (p == null || p.count < 2) { o.floorsDone = true; return false; }
            int band = p.BandOf(View(map.mapDrawer).CenterCell.z), n = 0; double most = Math.Min(6.0, Math.Max(AheadMs, frameMs * 0.06));
            while (o.floor < toFloor.Length)
            {
                int b = band + toFloor[o.floor]; if (b >= 0 && b < p.count && Floors.Shown(p, b))
                {
                    int dz = (b - band) * p.slot, lo = b * p.slot, hi = lo + p.slot - 1, x0 = Math.Max(0, v.minX) / Section.Size, x1 = Math.Min(o.nx - 1, v.maxX / Section.Size), z0 = Math.Max(lo, v.minZ + dz) / Section.Size, z1 = Math.Min(o.nz - 1, Math.Min(hi, v.maxZ + dz) / Section.Size);
                    for (int z = z0; z <= z1; z++) for (int x = x0; x <= x1; x++)
                        {
                            int i = o.At(x, z); if (!AnyDirty(o.s[x, z])) { if (o.made[i] == 0) { Made(o, i); past++; } continue; }
                            few.Clear(); few.Add(i); Make(o, map, few, false); o.seen[i] = time; few.Clear(); ahead++; floorsAhead++; n++; double ms = Ms(t); if (ms >= most) { aheadMs += ms; return true; }
                        }
                    floorViews++;
                }
                o.floor++;
            }
            o.floorsDone = true; return n > 0;
        }

        // ---------------- making squares ----------------
        sealed class NotReady : Exception { }
        [ThreadStatic] static bool worker; static bool sharing;
        // somebody else's code in there (also this mod's own timers) isn't made for several cores
        internal static readonly HashSet<string> Known = new HashSet<string> { Optimizations.Id };
        static bool Touched(MethodBase m) { var i = m == null ? null : Harmony.GetPatchInfo(m); return i != null && (i.Owners.Any(o => Optimizations.IsMine(o) && !Known.Contains(o)) || ModCompat.Others(m, ModCompat.For.Cores)); }
        static void Look()
        {
            looked = true; shared.Clear(); foreach (var t in new[] { "Terrain", "Watergen", "EdgeShadows", "SunShadows", "FogOfWar" }.Select(Kind)) if (!Touched(AccessTools.DeclaredMethod(t, "Regenerate")) && !Touched(AccessTools.PropertyGetter(t, "Visible"))) shared.Add(t);
            var used = new MethodBase[] { AccessTools.Method(typeof(MapDrawLayer), nameof(MapDrawLayer.GetSubMesh)), AccessTools.Method(typeof(LayerSubMesh), nameof(LayerSubMesh.FinalizeMesh)), AccessTools.Method(typeof(LayerSubMesh), nameof(LayerSubMesh.Clear)), AccessTools.Method(typeof(MapDrawLayer), "FinalizeMesh"), AccessTools.Method(typeof(MapDrawLayer), "ClearSubMeshes"), AccessTools.Method(typeof(SectionLayer_Terrain), "GetMaterialFor"), AccessTools.Method(typeof(TerrainGrid), nameof(TerrainGrid.GetMaterial)), AccessTools.Method(typeof(SectionLayerGeometryMaker_Solid), nameof(SectionLayerGeometryMaker_Solid.MakeBaseGeometry)) };
            if (used.Any(Touched)) shared.Clear();
        }
        // a ground picture that isn't known yet is made on the main thread
        [HarmonyPatch(typeof(TerrainGrid), nameof(TerrainGrid.GetMaterial))]
        static class Patch_Ground
        {
            static bool Prepare() => PlaidMod.Settings.speedMapPieces;
            static bool Prefix(Dictionary<ValueTuple<TerrainDef, bool, ColorDef>, Material> ___terrainMatCache, TerrainDef def, bool polluted, ColorDef color, ref Material __result)
            {
                if (!sharing || !worker) return true; if (___terrainMatCache.TryGetValue((def, polluted, color), out var m)) { __result = m; return false; } throw new NotReady();
            }
        }
        static readonly Func<SectionLayer_Terrain, CellTerrain, Material> GroundOf = AccessTools.MethodDelegate<Func<SectionLayer_Terrain, CellTerrain, Material>>(AccessTools.DeclaredMethod(typeof(SectionLayer_Terrain), "GetMaterialFor"));
        static void Grounds(SectionLayer_Terrain l, Map map, CellRect r)
        {
            var g = map.terrainGrid; r = r.ExpandedBy(1).ClipInsideMap(map); TerrainDef d0 = null; ColorDef c0 = null;
            for (int z = r.minZ; z <= r.maxZ; z++) for (int x = r.minX; x <= r.maxX; x++)
                {
                    var c = new IntVec3(x, 0, z); var d = g.TerrainAt(c); if (d == null) continue; var col = g.ColorAt(c); bool pol = c.IsPolluted(map); if (d == d0 && col == c0 && !pol) continue; d0 = pol ? null : d; c0 = col;
                    if (!d.dontRender) GroundOf(l, new CellTerrain(d, pol, map.snowGrid.GetDepth(c), c.GetSandDepth(map), col));
                }
        }
        static void Do(SectionLayer l)
        {
            try { l.Regenerate(); }
            catch (Exception e) { Log.Error($"Could not regenerate layer {l.ToStringSafe()}: {e}"); }
            l.Dirty = false;
        }
        static void Pack(SectionLayer l) { foreach (var m in l.subMeshes) if (m?.mesh != null) Flush(m.mesh); }
        // (benchmark) what the other cores made against the same made here; layers that didn't change this time are left out, their lists may be let go
        static readonly HashSet<SectionLayer> thisTime = new HashSet<SectionLayer>();
        static void Compare(Of o, List<int> which)
        {
            foreach (int i in which) foreach (var l in Layers(o[i]))
                {
                    if (l.Dirty || !thisTime.Contains(l)) continue; var was = l.subMeshes.Select(m => (m.material, v: m.verts.ToArray(), t: m.tris.ToArray(), c: m.colors.ToArray(), u: m.uvs.ToArray(), m.disabled, m.finalized)).ToList(); l.Regenerate(); compared++;
                    bool same = was.Count == l.subMeshes.Count; for (int k = 0; same && k < was.Count; k++) { var a = was[k]; var b = l.subMeshes[k]; same = ReferenceEquals(a.material, b.material) && a.disabled == b.disabled && a.finalized == b.finalized && a.v.AsSpan().SequenceEqual(b.verts.ToArray()) && a.t.AsSpan().SequenceEqual(b.tris.ToArray()) && a.u.AsSpan().SequenceEqual(b.uvs.ToArray()) && a.c.Length == b.colors.Count && a.c.Zip(b.colors, (x, y) => x.r == y.r && x.g == y.g && x.b == y.b && x.a == y.a).All(x => x); }
                    if (!same && wrong++ < 3) Log.Warning("[Gone to Plaid] a square's " + l.GetType().Name + " made by another core is different"); Pack(l);
                }
        }
        // as the game does it for a square in view: every layer marked or touched by a change, then their bounds for the engine
        // (with dice of its own: when somebody looks at a place must not change what happens in the game)
        static void Make(Of o, Map map, List<int> which, bool share) { Rand.PushState(); try { MakeThem(o, map, which, share); } finally { Rand.PopState(); } }
        static void MakeThem(Of o, Map map, List<int> which, bool share)
        {
            if (!looked) Look(); int n = which.Count;
            foreach (int i in which) { var s = o[i]; ulong f = s.dirtyFlags; if (f != 0) { foreach (var l in Layers(s)) if ((f & l.relevantChangeTypes) != 0) l.Dirty = true; s.dirtyFlags = 0; } Bounds(s) = s.CellRect; }
            if (share && shared.Count > 0)
            {
                if (Check) { thisTime.Clear(); foreach (int i in which) foreach (var l in Layers(o[i])) if (l.Dirty && l.Visible && shared.Contains(l.GetType())) thisTime.Add(l); }
                foreach (int i in which) foreach (var l in Layers(o[i])) if (l.Dirty && l.Visible && l.GetType() == typeof(SectionLayer_Terrain) && shared.Contains(typeof(SectionLayer_Terrain))) Grounds((SectionLayer_Terrain)l, map, o[i].CellRect);
                sharing = true; try
                {
                    WorkScheduler.For(n, 1, (a, b) =>
                    {
                        worker = true; try
                        {
                            for (int k = a; k < b; k++) foreach (var l in Layers(o[which[k]])) if (l.Dirty && l.Visible && shared.Contains(l.GetType())) { try { l.Regenerate(); Pack(l); l.Dirty = false; } catch (Exception) { System.Threading.Interlocked.Increment(ref notReady); } }      // left marked: the main thread makes it, and says what is wrong if it still is
                        }
                        finally { worker = false; }
                    });
                }
                finally { sharing = false; }
            }
            if (Check && share && shared.Count > 0) Compare(o, which);
            foreach (int i in which) foreach (var l in Layers(o[i])) if (l.Dirty) Do(l);
            if (share) WorkScheduler.For(n, 1, (a, b) => { for (int k = a; k < b; k++) foreach (var l in Layers(o[which[k]])) Pack(l); });
            foreach (int i in which)
            {
                var s = o[i]; var ls = Layers(s); foreach (var l in ls) if (!(l is SectionLayer_Dynamic)) Bounds(s) = Bounds(s).Encapsulate(l.GetBoundaryRect());
                foreach (var l in ls) l.RefreshSubMeshBounds(); AnyDirty(s) = false; Made(o, i); KeptDraws.Changed(s); if (floors != null) { floorsTold?.Invoke(s); quietMade++; }
            }
        }

        // ---------------- letting go ----------------
        static readonly Dictionary<Type, bool> ownDispose = new Dictionary<Type, bool>();
        static bool Plain(SectionLayer l) { var t = l.GetType(); if (!ownDispose.TryGetValue(t, out bool b)) ownDispose[t] = b = AccessTools.Method(t, nameof(MapDrawLayer.Dispose), Type.EmptyTypes)?.DeclaringType == typeof(MapDrawLayer); return b; }
        // squares long out of view are only marked again, their pictures given back
        static void Drop(Of o, int x0, int x1, int z0, int z1, int time)
        {
            for (int k = 0, done = 0; k < 64 && done < 8 && o.list.Count > Keep; k++)
            {
                if (o.drop >= o.list.Count) o.drop = 0; int at = o.drop, i = o.list[at], x = i % o.nx, z = i / o.nx; if (time - o.seen[i] < Unseen || x >= x0 - o.reach && x <= x1 + o.reach && z >= z0 - o.reach && z <= z1 + o.reach) { o.drop++; continue; }
                var s = o[i]; foreach (var l in Layers(s)) if (l.Visible && Plain(l)) { l.Dispose(); l.Dirty = true; AnyDirty(s) = true; }
                o.made[i] = 0; o.list[at] = o.list[o.list.Count - 1]; o.list.RemoveAt(o.list.Count - 1); dropped++; done++;
            }
        }
        // Beside As above, So below II nothing was let go of: every square ever looked at stayed, on every floor, with 1 to 1.5 MB each. After 9,000 squares (20 minutes of looking around) that was more than 10 GB.
        // Now squares that nobody has looked at for a minute go once there are more than FloorsKeep, except on the floor in view and right beside it. Only the pictures of layers that are nothing but pictures go; layers of other mods that hold on to their parts stay as they are.
        // A square let go of is marked as changed, so whoever wants to draw it makes it first, and that mod is told that it changed.
        public static int FloorsKeep = 1200; const int Minute = 60000; public static long floorsDropped, layersDropped;
        static readonly Dictionary<Type, bool> justPicture = new Dictionary<Type, bool>();
        static bool JustPicture(SectionLayer l)
        {
            var t = l.GetType(); if (justPicture.TryGetValue(t, out bool b)) return b; b = Plain(l);
            for (var c = t; b && c != null && c != typeof(SectionLayer) && c != typeof(MapDrawLayer); c = c.BaseType) if (c.Assembly != typeof(Section).Assembly) foreach (var f in c.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)) if (Holds(f.FieldType)) { b = false; break; }
            return justPicture[t] = b;
        }
        // could this field keep a part of a picture?
        static bool Holds(Type f) { if (f.IsPrimitive || f.IsEnum || f == typeof(string) || typeof(Def).IsAssignableFrom(f) || f == typeof(CellRect) || f == typeof(IntVec3) || f == typeof(IntVec2)) return false; if (f == typeof(Map) || f == typeof(Section)) return false; if (f.IsArray) return Holds(f.GetElementType()); if (f.IsGenericType) return f.GetGenericArguments().Any(Holds); return true; }
        static void Looked(Section s) { var d = s.map?.mapDrawer; if (d == null || !all.TryGetValue(d, out var o)) return; int i = o.At(s.botLeft.x / Section.Size, s.botLeft.z / Section.Size); if ((uint)i >= (uint)o.seen.Length) return; o.seen[i] = Environment.TickCount; Made(o, i); }
        static void DropFloors(Of o, Map map, int time)
        {
            var p = Floors.Of(map); if (p == null) return; int band = p.BandOf(View(map.mapDrawer).CenterCell.z);
            for (int k = 0, done = 0; k < 64 && done < 3 && o.list.Count > FloorsKeep; k++)
            {
                if (o.drop >= o.list.Count) o.drop = 0; int at = o.drop, i = o.list[at]; if (time - o.seen[i] < Minute) { o.drop++; continue; } var s = o[i]; int b = p.BandOf(s.botLeft.z + Section.Size / 2);
                if (Math.Abs(b - band) <= 1 && time - o.seen[i] < 5 * Minute || AnyDirty(s) && s.dirtyFlags != 0) { o.drop++; continue; }
                int n = 0; foreach (var l in Layers(s)) if (l.Visible && l.subMeshes.Count > 0 && JustPicture(l)) { l.Dispose(); l.Dirty = true; n++; }
                if (n > 0) { AnyDirty(s) = true; floorsTold?.Invoke(s); floorsDropped++; layersDropped += n; done++; } o.made[i] = 0; o.list[at] = o.list[o.list.Count - 1]; o.list.RemoveAt(o.list.Count - 1);
            }
        }
        // everything out of view, now; made again when it comes into view
        internal static int LetGoNow(MapDrawer d, bool shown)
        {
            if (!OnDemand) return 0; var o = Get(d); if (o == null) return 0; int x0 = 1 << 20, x1 = -(1 << 20), z0 = x0, z1 = x1; if (shown) { var v = View(d); x0 = (v.minX - Over) / Section.Size; x1 = (v.maxX + Over) / Section.Size; z0 = (v.minZ - Over) / Section.Size; z1 = (v.maxZ + Over) / Section.Size; }
            int keep = Keep, unseen = Unseen, had = o.list.Count; Keep = 0; Unseen = int.MinValue; try { for (int left = o.list.Count; left > 0;) { int n = o.list.Count; o.drop = 0; for (int k = 0; k < 1 + n / 8; k++) Drop(o, x0, x1, z0, z1, Environment.TickCount); if (o.list.Count == n) break; left = o.list.Count; } } finally { Keep = keep; Unseen = unseen; }
            return had - o.list.Count;
        }
        static void Sweep(Of o, int time)
        {
            long t = Stopwatch.GetTimestamp(); int n = Math.Min(16, o.list.Count), did = 0;
            for (int k = 0; k < n && did < 4; k++)
            {
                if (o.sweep >= o.list.Count) o.sweep = 0; int i = o.list[o.sweep++]; var s = o[i]; bool loaded = false;
                foreach (var l in Layers(s)) { if (l.GetType().Assembly != typeof(Section).Assembly) continue; foreach (var m in l.subMeshes) if (m.mesh != null && Loaded(m.mesh)) { loaded = true; break; } if (loaded) break; }
                if (!loaded) { o.loadedAt[i] = 0; continue; } if (o.loadedAt[i] == 0) { o.loadedAt[i] = time | 1; continue; } if (time - o.loadedAt[i] < Settled || AnyDirty(s)) continue;
                Shrink(s); o.loadedAt[i] = 0; small++; did++;
            }
            smallMs += Ms(t);
        }
        static void Free<T>(List<T> l) { if (l != null && l.Capacity > 0) { l.Clear(); l.Capacity = 0; } }
        internal static void Shrink(Section s)
        {
            foreach (var l in Layers(s))
            {
                if (l.GetType().Assembly != typeof(Section).Assembly) continue; bool light = l is SectionLayer_LightingOverlay;      // the light layer knows by its points that its base is there
                foreach (var m in l.subMeshes)
                {
                    if (m.mesh == null || Dirty(m.mesh)) continue;
                    if (!light) Free(m.verts); Free(m.tris); Free(m.colors); Free(m.uvs); Free(m.uvsChannelTwo); Free(m.normals); if (Loaded(m.mesh) && m.mesh.isReadable) Discard(m.mesh);
                }
            }
        }

        // ---------------- nothing there: no snow, no sand, no fog on or beside a square ----------------
        static readonly AccessTools.FieldRef<SectionLayer, Section> SectionOf = AccessTools.FieldRefAccess<SectionLayer, Section>("section");
        static bool Nothing(MapDrawLayer l, Material m) { var s = l.GetSubMesh(m); if (s == null) return true; s.disabled = true; return false; }
        static unsafe bool Empty(Unity.Collections.NativeArray<float> depth, Map map, CellRect r)
        {
            r = r.ExpandedBy(1).ClipInsideMap(map); int w = map.Size.x; if (!depth.IsCreated) return false; var all = new ReadOnlySpan<float>(depth.GetUnsafeReadOnlyPtr(), depth.Length); for (int z = r.minZ; z <= r.maxZ; z++) if (all.Slice(z * w + r.minX, r.Width).IndexOfAnyExcept(0f) >= 0) return false; return true;
        }
        [HarmonyPatch(typeof(SectionLayer_Snow), nameof(SectionLayer_Snow.Regenerate))]
        static class Patch_Snow
        {
            static bool Prepare() => PlaidMod.Settings.speedMapPieces;
            static bool Prefix(SectionLayer_Snow __instance) { if (!OnDemand) return true; var s = SectionOf(__instance); return !Empty(s.map.snowGrid.DepthGrid_Unsafe, s.map, s.CellRect) || Nothing(__instance, MatBases.Snow); }
        }
        [HarmonyPatch(typeof(SectionLayer_Sand), nameof(SectionLayer_Sand.Regenerate))]
        static class Patch_Sand
        {
            static bool Prepare() => PlaidMod.Settings.speedMapPieces;
            static bool Prefix(SectionLayer_Sand __instance) { if (!OnDemand) return true; var s = SectionOf(__instance); return ModsConfig.OdysseyActive && !Empty(s.map.sandGrid.DepthGrid_Unsafe, s.map, s.CellRect) || Nothing(__instance, MatBases.Sand); }
        }
        [HarmonyPatch(typeof(SectionLayer_FogOfWar), nameof(SectionLayer_FogOfWar.Regenerate))]
        static class Patch_Fog
        {
            static bool Prepare() => PlaidMod.Settings.speedMapPieces;
            static bool Prefix(SectionLayer_FogOfWar __instance)
            {
                if (!OnDemand) return true; var s = SectionOf(__instance); var r = s.CellRect.ExpandedBy(1).ClipInsideMap(s.map); int w = s.map.Size.x; var fog = s.map.fogGrid.FogGrid_Unsafe;
                for (int z = r.minZ; z <= r.maxZ; z++) for (int i = z * w + r.minX, e = i + r.Width; i < e; i++) if (fog.IsSet(i)) return true; return Nothing(__instance, MatBases.FogOfWar);
            }
        }

        public static string Report()
        {
            var sb = new System.Text.StringBuilder("map squares: "); if (problem != "") sb.Append("PROBLEM " + problem + "; "); if (!OnDemand && !LetGo && !Quiet) return sb.Append("the game's way").ToString(); if (Quiet) sb.Append("beside As above, So below II, on maps with more than " + QuietFrom + " squares: ");
            return sb.Append($"{later:N0} only marked while loading ({empty:N0} without layers, {filled:N0} given theirs later); {asksSaved:N0} questions whether something changed not asked ({asked:N0} squares asked, {missed:N0} of them marked without a word, {stays:N0} kept for the next picture, {unneeded:N0} marks not needed for squares without layers);  {now:N0} made when they came into view ({again:N0} of them had changed out of view) in {nowMs:0.0} ms ({jumps} times more than 20 at once, the longest {worstMs:0.0} ms for {worstOf}), {ahead:N0} made ahead in {aheadMs:0} ms{(floorsAhead > 0 ? $" ({floorsAhead:N0} of them one floor up or down, {floorViews:N0} views ready)" : "")}, {past:N0} by the game itself; at most {most:N0} there at once, {dropped + floorsDropped:N0} let go again{(floorsDropped > 0 ? $" ({floorsDropped:N0} of floors, {layersDropped:N0} pictures)" : "")}; {small:N0} made small in {smallMs:0.0} ms; left for the main thread {notReady}" + (compared > 0 ? $"; compared {compared:N0}, wrong {wrong}" : "")).ToString();
        }
    }
}
