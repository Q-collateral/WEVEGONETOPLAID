using System; using System.Collections.Generic; using System.Numerics; using System.Reflection; using System.Reflection.Emit; using System.Runtime.CompilerServices; using System.Runtime.Intrinsics; using System.Runtime.Intrinsics.X86; using System.Threading; using HarmonyLib; using UnityEngine; using Unity.Collections; using Unity.Collections.LowLevel.Unsafe; using Unity.Jobs; using Verse; using Verse.Glow;

namespace GoneToPlaid
{
    // Bringing the light of a map up to date, so that it costs what has changed and not what there is.
    //  - Which tiles need it: one bit for each tile and one for each square of 64 x 64. The game (and this mod until 25 December) asked every tile of the map whether it is marked, each time a single light changed: 49 million
    //    tiles on 7000 x 7000. Now only marked squares are looked at. A lamp marks the area it reaches in one go, row by row, instead of tile by tile.
    //  - A square adds up its lights one after the other, eight tiles at once, instead of asking every tile for its lights.
    //  - How far a light shines: lights with nothing in their way all point at the same picture of their kind. The others get one of their own and spread as rows of bits (LightWalk) instead of tile by tile through a sorted queue.
    //  - Little work is done at once, without waking other threads.
    //  - Every light gets the room its reach needs instead of 26 KB (LightRoom).
    public static unsafe class LightsFast
    {
        internal sealed class Marks { public readonly TileMap tiles, squares; public bool all = true; public readonly Index index; public Marks(int w, int h) { tiles = new TileMap(w, h); squares = new TileMap(w + 63 >> 6, h + 63 >> 6); index = new Index(squares.w, squares.h); } }
        // Which lights reach which square of 64 x 64, kept from one time to the next. A light is known by the number of its place (that stays the same as long as it burns; its place in the game's list doesn't). New lights go
        // to the end of the game's list and of these, so both are in the same order.
        internal struct Reach { public int x, z, D; public float over; public bool cave; public Color32* shared; }
        internal sealed class Index
        {
            public readonly int sw, sh; public readonly List<int>[] near; public Reach[] of = new Reach[256]; public int[] order = new int[256]; public int count, caves; public bool stale = true, unsure = true; public int waiting; public readonly List<int> dirty = new List<int>(); readonly Dictionary<int, int> lamp = new Dictionary<int, int>(); public Index(int w, int h) { sw = w; sh = h; near = new List<int>[w * h]; }
            void Squares(in Reach r, out int x0, out int z0, out int x1, out int z1) { x0 = Math.Max(r.x, 0) >> 6; z0 = Math.Max(r.z, 0) >> 6; x1 = Math.Min(r.x + r.D - 1 >> 6, sw - 1); z1 = Math.Min(r.z + r.D - 1 >> 6, sh - 1); }
            public void Add(in GlowLight l, bool again = false)
            {
                int i = l.localGlowPoolIndex; if (i >= of.Length) Array.Resize(ref of, Math.Max(i + 1, of.Length * 2)); if (count == order.Length) Array.Resize(ref order, count * 2); order[count++] = i; ref var r = ref of[i]; r.x = l.localGlowGridStartPos.x; r.z = l.localGlowGridStartPos.z; r.D = l.diameter; r.over = l.overlightRadius; r.cave = l.isCavePlant; if (!again) r.shared = null; if (r.cave) caves++; if (!l.isTerrain && !l.isCustom) lamp[l.id] = i;
                Squares(in r, out int x0, out int z0, out int x1, out int z1); for (int z = z0; z <= z1; z++) for (int x = x0; x <= x1; x++) (near[z * sw + x] ??= new List<int>()).Add(i);
            }
            public int Find(int id) => lamp.TryGetValue(id, out int i) ? At(i) : -1; public int At(int place) => Array.IndexOf(order, place, 0, count);
            public void Remove(int at, int id) { int i = order[at]; Array.Copy(order, at + 1, order, at, --count - at); if (of[i].cave) caves--; lamp.Remove(id); Squares(in of[i], out int x0, out int z0, out int x1, out int z1); for (int z = z0; z <= z1; z++) for (int x = x0; x <= x1; x++) { var l = near[z * sw + x]; int k = l.LastIndexOf(i); if (k >= 0) l.RemoveAt(k); } if (dirty.Count > 0) dirty.Remove(i); }
            // someone else has put lights on the list or taken them off: read all of them again
            public Index Fresh(NativeList<GlowLight> lights) { int n = lights.Length; if (!stale && n == count) { if (n == 0) return this; ref var one = ref lights.GetUnsafePtr()[(int)(updates % n)]; if (order[updates % n] == one.localGlowPoolIndex && of[one.localGlowPoolIndex].x == one.localGlowGridStartPos.x && of[one.localGlowPoolIndex].z == one.localGlowGridStartPos.z) return this; } readAgain++; stale = false; unsure = true; count = caves = 0; lamp.Clear(); dirty.Clear(); foreach (var l in near) l?.Clear(); if (n > 0) { var p = lights.GetUnsafePtr(); for (int i = 0; i < n; i++) Add(in p[i], true); } return this; }
        }
        static bool own; public static long readAgain;
        [HarmonyPatch(typeof(GlowGrid.GlowPool), nameof(GlowGrid.GlowPool.Take))] static class Patch_Take { static bool Prepare() => Wanted; static void Postfix() { if (!own) others++; } }
        [HarmonyPatch(typeof(GlowGrid.GlowPool), nameof(GlowGrid.GlowPool.ReturnSet))] static class Patch_Return { static bool Prepare() => Wanted; static void Postfix() { if (!own) others++; } }
        static int others, othersSeen;
        static readonly ConditionalWeakTable<GlowGrid, Marks> of = new ConditionalWeakTable<GlowGrid, Marks>(); public static long updates, squaresDone, tilesDone, lightsLooked, lightsTaken, walked, copied, slowly, atOnce; static bool Wanted => PlaidMod.Settings.speedGlowGrid && AccessTools.Inner(typeof(GlowGrid), "CombineColorsJob") != null;
        public static string Report() => updates + walked + copied == 0 ? "" : $"light: {updates:N0} times up to date ({atOnce:N0} jobs small enough to be done at once), {squaresDone:N0} squares, {tilesDone:N0} tiles, {lightsTaken:N0} of {lightsLooked:N0} lights near them; {copied:N0} times a light took the shared picture of its kind, spread {walked:N0} as bits, {slowly:N0} by the game's code; list of all lights read {readAgain:N0} times; one set of colours on {OneColour.once:N0} maps, {OneColour.split:N0} needed a second one for cave plants"; public static void Zero() => updates = squaresDone = tilesDone = lightsLooked = lightsTaken = walked = copied = slowly = atOnce = readAgain = 0;
        internal static bool Live => Templates.On && !GlowCombineFast.off && GlowCombineFast.problem.Length == 0; internal static bool Leave(GlowGrid g) { if (!of.TryGetValue(g, out _)) return false; OwnPictures(g); return of.Remove(g); }
        static Marks Of(GlowGrid g) => of.GetValue(g, k => new Marks(k.map.Size.x, k.map.Size.z));     // (what was marked before this was made isn't known: the first time everything)

        // ---- marking what has to be done again
        [HarmonyPatch(typeof(GlowGrid), "DirtyCell")]
        static class Patch_Mark { static bool Prepare() => Wanted; static void Postfix(GlowGrid __instance, IntVec3 __0) { if (!Live || !__instance.hasRunInitially) return; var m = Of(__instance); if (!m.tiles.Inside(__0.x, __0.z)) return; m.tiles.Add(__0.x, __0.z); m.squares.Add(__0.x >> 6, __0.z >> 6); } }
        // the same as GlowGrid.DirtyCell for every tile of the area: the light itself, the pieces of the drawn map (17 x 17 tiles; for roofs also those of the tiles around), and those who want to hear of it
        static void Mark(GlowGrid g, CellRect r)
        {
            if (!g.hasRunInitially || !g.dirtyCells.IsCreated) return; var m = Of(g); int x0 = Math.Max(r.minX, 0), z0 = Math.Max(r.minZ, 0), x1 = Math.Min(r.maxX, m.tiles.w - 1), z1 = Math.Min(r.maxZ, m.tiles.h - 1); if (x0 > x1 || z0 > z1) return;
            m.tiles.Fill(x0, z0, x1, z1); m.squares.Fill(x0 >> 6, z0 >> 6, x1 >> 6, z1 >> 6); g.anyDirtyCell = true; var map = g.map;
            if (Current.ProgramState == ProgramState.Playing && map.mapDrawer != null) { Pieces(map, x0, z0, x1, z1, RimWorld.MapMeshFlagDefOf.GroundGlow); Pieces(map, Math.Max(x0 - 1, 0), Math.Max(z0 - 1, 0), Math.Min(x1 + 1, m.tiles.w - 1), Math.Min(z1 + 1, m.tiles.h - 1), RimWorld.MapMeshFlagDefOf.Roofs); }
            var hear = map.events == null ? null : hears(map.events) as Delegate; if (hear != null && (hear.GetInvocationList().Length > 1 || map.GameConditionManager?.GetActiveCondition<RimWorld.GameCondition_UnnaturalDarkness>() != null)) for (int z = z0; z <= z1; z++) for (int x = x0; x <= x1; x++) map.events.Notify_GlowChanged(new IntVec3(x, 0, z));
        }
        static readonly AccessTools.FieldRef<MapEvents, object> hears = AccessTools.FieldRefAccess<MapEvents, object>("GlowChanged");
        static void Pieces(Map map, int x0, int z0, int x1, int z1, ulong what) { for (int z = z0 / 17; z <= z1 / 17; z++) for (int x = x0 / 17; x <= x1 / 17; x++) map.mapDrawer.MapMeshDirty(new IntVec3(Math.Max(x * 17, x0), 0, Math.Max(z * 17, z0)), what, false, false); }
        [HarmonyPatch(typeof(GlowGrid), nameof(GlowGrid.RegisterGlower))]
        static class Patch_On
        {
            static bool Prepare() => Wanted; static bool Prefix(GlowGrid __instance, CompGlower __0) { if (!Live) return true; if (!__instance.litGlowers.Add(__0)) return false; GlowLight l; var ix = Read(__instance); LightRoom.Need(__0.GlowRadius, true); own = true; try { l = new GlowLight(__0, __instance.glowPool.Take()); } finally { own = false; LightRoom.Need(-1f); } __instance.lights.Add(l); ix.Add(in l); if (l.dirty) ix.dirty.Add(l.localGlowPoolIndex); __instance.anyDirtyLight = true; ix.waiting++; Mark(__instance, l.AffectedRect); return false; }
        }
        [HarmonyPatch(typeof(GlowGrid), nameof(GlowGrid.DeRegisterGlower))]
        static class Patch_Off
        {
            static bool Prepare() => Wanted; static bool Prefix(GlowGrid __instance, CompGlower __0) { if (!Live) return true; if (!__instance.litGlowers.Remove(__0) || !__instance.lights.IsCreated) return false; var ix = Read(__instance); int id = __0.parent.thingIDNumber, i = ix.Find(id); if (i < 0) { ix.stale = true; i = __instance.GetGlowerIndex(__0); } var l = __instance.lights[i]; ix.waiting++; Mark(__instance, l.AffectedRect); own = true; try { __instance.glowPool.ReturnSet(l.localGlowPoolIndex); } finally { own = false; } __instance.lights.RemoveAt(i); if (!ix.stale) ix.Remove(i, id); return false; }
        }
        // (several maps share one count of what others did: then all of them are read again)
        static Index Read(GlowGrid g) { var ix = Of(g).index; if (others != othersSeen) { othersSeen = others; foreach (var (_, m) in of) m.index.stale = true; } return ix.Fresh(g.lights); }
        [HarmonyPatch(typeof(GlowGrid), "DirtyLightsAround")]
        static class Patch_Around
        {
            static bool Prepare() => Wanted; static bool Prefix(GlowGrid __instance, IntVec3 __0)
            {
                if (!Live) return true; if (!__instance.hasRunInitially || __instance.lights.Length == 0) return false; var ix = Read(__instance); var there = ix.near[(__0.z >> 6) * ix.sw + (__0.x >> 6)]; if (there == null || there.Count == 0) return false; var p = __instance.lights.GetUnsafePtr();
                foreach (int i in there) { ref var r = ref ix.of[i]; if ((uint)(__0.x - r.x) >= (uint)r.D || (uint)(__0.z - r.z) >= (uint)r.D) continue; ref var l = ref p[ix.At(i)]; if (l.dirty) continue; l.dirty = true; ix.dirty.Add(i); ix.waiting++; Mark(__instance, l.AffectedRect); __instance.anyDirtyLight = true; } return false;
            }
        }

        // the colour a light has at one tile of its area, wherever its picture is kept
        internal static Color32 Colour(GlowGrid g, NativeList<LocalGlowArea> pool, int place, int i) { if (g != null && of.TryGetValue(g, out var m)) { var o = m.index.of; if (place < o.Length && o[place].shared != null) return o[place].shared[i]; } return pool[place].colors[i]; }

        // how many lights came, went or got a wall in their way since the last time (0 as well if nobody counted)
        internal static int Waiting(GlowGrid g) => of.TryGetValue(g, out var m) ? m.index.waiting : 0;
        internal static void Done(GlowGrid g) { if (of.TryGetValue(g, out var m)) m.index.waiting = 0; }

        // ---- adding up the lights
        // false: this goes the old way
        internal static bool Partly(GlowGrid g, ref GlowCombineFast.FastJob f, JobHandle after, out JobHandle handle)
        {
            handle = default; if (g == null || g.map.Size.y != 1) return false;
            var m = Of(g); bool all = f.allDirty || m.all; m.all = false; int w = m.tiles.w, sw = m.squares.w, sh = m.squares.h; if (all) m.squares.Fill(0, 0, sw - 1, sh - 1); var list = new List<int>(); for (int i = m.squares.Next(-1); i >= 0; i = m.squares.Next(i)) list.Add(i); updates++; squaresDone += list.Count; m.squares.Clear(); if (list.Count == 0) { handle = after; return true; }
            var ix = Read(g); if (ix.caves > 0 && OneColour.Same(g)) { OneColour.Split(g); f.glowNoCave = g.accumulatedGlowNoCavePlants; } long much = 0; foreach (int i in list) much += ix.near[i]?.Count ?? 0; lightsLooked += ix.count; lightsTaken += much;
            var job = new SquareJob { f = f, squares = list.ToArray(), ix = ix, tiles = m.tiles, sw = sw, all = all }; if (list.Count <= 4 && much <= 200) { after.Complete(); for (int k = 0; k < list.Count; k++) job.Execute(k); atOnce++; handle = after; } else handle = IJobParallelForExtensions.Schedule(job, list.Count, 1, after); return true;
        }

        // one square of 64 x 64 tiles: its lights in the order of the game's list, so that every tile adds up the same colours in the same order as in the game
        struct SquareJob : IJobParallelFor
        {
            public GlowCombineFast.FastJob f; public int[] squares; public Index ix; public TileMap tiles; public int sw; public bool all; [ThreadStatic] static uint[] sums, sumsNoCave;
            public void Execute(int k)
            {
                int bx = squares[k] % sw, bz = squares[k] / sw, w = tiles.w, x0 = bx << 6, z0 = bz << 6, zs = Math.Min(64, tiles.h - z0), row = tiles.row; ulong wide = w - x0 >= 64 ? ~0UL : (1UL << w - x0) - 1, any = 0; int first = 64, last = -1; long done = 0; sums ??= new uint[4096 + 8]; sumsNoCave ??= new uint[4096 + 8];
                fixed (ulong* marked = &tiles.b[z0 * row + bx]) fixed (uint* a = sums, b = sumsNoCave)
                {
                    if (all) { any = wide; first = 0; last = zs - 1; } else for (int z = 0; z < zs; z++) { ulong v = marked[z * row]; if (v == 0) continue; any |= v; if (first == 64) first = z; last = z; } if (last < 0) return; int cx0 = BitOperations.TrailingZeroCount(any) & ~7, cx1 = 63 - BitOperations.LeadingZeroCount(any); new Span<uint>(a + (first << 6), last - first + 1 << 6).Clear(); bool cave = false; var there = ix.near[squares[k]]; int end = there?.Count ?? 0;
                    for (int q = 0; q < end; q++) if (ix.of[there[q]].cave) { cave = true; break; } if (cave) new Span<uint>(b + (first << 6), last - first + 1 << 6).Clear();
                    // lava first: the ground is there before the lamps are, and where it gets brighter than white the order counts
                    if (f.lake != null && f.lake.lava.Any(x0 - 2, z0 - 2, x0 + 65, z0 + 65)) for (int z = first; z <= last; z++) for (ulong u = (all ? wide : marked[z * row]) & NearLava(f.lake.lava, bx, z0 + z); u != 0; u &= u - 1) { int x = BitOperations.TrailingZeroCount(u); if (LavaLight.At(f.lake, x0 + x, z0 + z, in f.wall, f.width, out Color32 shine)) { uint* s = a + (z << 6) + x; GlowCombineFast.FastJob.AddColors(ref *(Color32*)s, ref shine, 0f); if (cave) b[(z << 6) + x] = *s; } }
                    for (int q = 0; q < end; q++)
                    {
                        int place = there[q]; ref var l = ref ix.of[place]; int D = l.D, lx = l.x - x0, lz = l.z - z0, ax = Math.Max(lx, cx0), bx1 = Math.Min(lx + D - 1, cx1), az = Math.Max(lz, first), ez = Math.Min(lz + D - 1, last), n = bx1 - ax + 1; if (n <= 0) continue; uint* c = l.shared != null ? (uint*)l.shared : (uint*)f.pool[place].colors.Ptr; bool toB = cave && !l.cave;
                        for (int z = az; z <= ez; z++) { if (!all && marked[z * row] == 0) continue; uint* from1 = c + (z - lz) * D + (ax - lx); AddRow(a + (z << 6) + ax, from1, n, l.over); if (toB) AddRow(b + (z << 6) + ax, from1, n, l.over); }
                    }
                    var glow = (uint*)f.glow.GetUnsafePtr(); var glowB = (uint*)f.glowNoCave.GetUnsafePtr(); uint* b2 = cave ? b : a;
                    for (int z = first; z <= last; z++)
                    {
                        ulong v = all ? wide : marked[z * row]; if (v == 0) continue; if (!all) marked[z * row] = 0; done += BitOperations.PopCount(v); long at = (long)(z0 + z) * w + x0; if (all) marked[z * row] = 0; uint* s = a + (z << 6), t = b2 + (z << 6);
                        if (v == ~0UL) { Buffer.MemoryCopy(s, glow + at, 256, 256); if (glowB != glow) Buffer.MemoryCopy(t, glowB + at, 256, 256); } else for (ulong u = v; u != 0; u &= u - 1) { int x = BitOperations.TrailingZeroCount(u); glow[at + x] = s[x]; glowB[at + x] = t[x]; }
                        // one tile in 4,096: the game's way must give the same two colours
                        int c0 = (int)(-at & 4095); if (c0 < 64 && (v >> c0 & 1) != 0) f.Check((int)at + c0, new IntVec3(x0 + c0, 0, z0 + z), *(Color32*)(s + c0), *(Color32*)(t + c0));
                    }
                }
                Interlocked.Add(ref tilesDone, done);
            }
        }

        // of the 64 tiles of number k in row z: those with lava on one of the 13 tiles that can light them
        static ulong NearLava(TileMap t, int k, int z)
        {
            ulong Row(int zz, int by) { if ((uint)zz >= (uint)t.h) return 0; int at = zz * t.row + k; ulong o = t.b[at], n = o; if (by == 0) return o; ulong west = k > 0 ? t.b[at - 1] : 0, east = k + 1 < t.row ? t.b[at + 1] : 0; n |= o << 1 | west >> 63 | o >> 1 | east << 63; if (by == 2) n |= o << 2 | west >> 62 | o >> 2 | east << 62; return n; }
            return Row(z, 2) | Row(z - 1, 1) | Row(z + 1, 1) | Row(z - 2, 0) | Row(z + 2, 0);
        }
        // the game's AddColors for a row of tiles: red, green and blue are added; if one of them goes above 255 all three are made smaller by the same factor. The last byte is 1 where a light is close enough to be "overlight".
        internal static void AddRow(uint* sum, uint* add, int n, float over)
        {
            int i = 0;
            if (Avx2.IsSupported)
            {
                var rgb = Vector256.Create(0x00FFFFFFu); var one = Vector256.Create(0x01000000u); var byteOf = Vector256.Create(255); var most = Vector256.Create(255f); var limit = Vector256.Create(over); bool near = over > 0f;
                for (; i < n; i += 8)
                {
                    int left = n - i; Vector256<uint> c, s, keep = default; if (left >= 8) { c = Avx.LoadVector256(add + i); s = Avx.LoadVector256(sum + i); } else { keep = Avx2.CompareGreaterThan(Vector256.Create(left), Vector256.Create(0, 1, 2, 3, 4, 5, 6, 7)).AsUInt32(); c = Avx2.MaskLoad(add + i, keep); s = Avx2.MaskLoad(sum + i, keep); }
                    var colour = Avx2.And(c, rgb); if (Avx.TestZ(colour, colour)) continue; var plain = Avx2.Add(s.AsByte(), colour.AsByte()); var full = Avx2.AddSaturate(s.AsByte(), colour.AsByte()); Vector256<uint> o;
                    if (Avx2.MoveMask(Avx2.CompareEqual(plain, full)) == -1) o = plain.AsUInt32();
                    else
                    {
                        var si = s.AsInt32(); var ci = colour.AsInt32(); var r = Avx2.Add(Avx2.And(si, byteOf), Avx2.And(ci, byteOf)); var g = Avx2.Add(Avx2.And(Avx2.ShiftRightLogical(si, 8), byteOf), Avx2.And(Avx2.ShiftRightLogical(ci, 8), byteOf)); var b = Avx2.Add(Avx2.And(Avx2.ShiftRightLogical(si, 16), byteOf), Avx2.And(Avx2.ShiftRightLogical(ci, 16), byteOf));
                        var top = Avx2.Max(r, Avx2.Max(g, b)); var tf = Avx.ConvertToVector256Single(Avx2.Max(top, byteOf)); // (nothing above 255: divided by 255 and multiplied by 255; whole numbers this small stay what they are)
                        Vector256<int> Down(Vector256<int> v) => Avx.ConvertToVector256Int32WithTruncation(Avx.Divide(Avx.Multiply(Avx.ConvertToVector256Single(v), most), tf));
                        o = Avx2.Or(Avx2.Or(Down(r), Avx2.ShiftLeftLogical(Down(g), 8)), Avx2.Or(Avx2.ShiftLeftLogical(Down(b), 16), Avx2.AndNot(rgb.AsInt32(), si))).AsUInt32();
                    }
                    if (near) { var lit = Avx2.CompareEqual(colour, Vector256<uint>.Zero); var close = Avx.CompareLessThan(Avx.ConvertToVector256Single(Avx2.ShiftRightLogical(c, 24).AsInt32()), limit).AsUInt32(); var set = Avx2.AndNot(lit, close); o = Avx2.BlendVariable(o, Avx2.Or(Avx2.And(o, rgb), one), set); }
                    if (left >= 8) Avx.Store(sum + i, o); else Avx2.MaskStore(sum + i, keep, o);
                }
                return;
            }
            for (; i < n; i++) GlowCombineFast.FastJob.AddColors(ref *(Color32*)(sum + i), ref *(Color32*)(add + i), over);
        }

        // ---- how far each light shines
        internal sealed class Look { public Color32* at; public Color32[] open, byStep; public LightWalk.Steps steps; }
        static readonly Dictionary<(float, int, int, int, int), Look> looks = new Dictionary<(float, int, int, int, int), Look>(); internal static void Forget() => looks.Clear(); static (float, int, int, int, int) Kind(in GlowLight l) => (l.glowRadius, l.glowColor.r, l.glowColor.g, l.glowColor.b, l.glowColor.a);
        [HarmonyPatch(typeof(GlowGrid), nameof(GlowGrid.GlowGridUpdate_First))]
        static class Patch_Spread
        {
            static bool Prepare() => Wanted;
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
            {
                int n = 0; foreach (var c in code) { if ((c.opcode == OpCodes.Call || c.opcode == OpCodes.Callvirt) && c.operand is MethodInfo m && m.IsGenericMethod && m.Name == "Schedule" && m.DeclaringType == typeof(IJobParallelForExtensions) && m.GetGenericArguments()[0] == typeof(ComputeGlowGridsJob)) { c.opcode = OpCodes.Call; c.operand = AccessTools.Method(typeof(LightsFast), nameof(Spread)); n++; } yield return c; }
                if (n != 1) Log.Warning("[Gone to Plaid] The spreading of light looks different in this game version; each light is walked tile by tile.");
            }
        }
        public static JobHandle Spread(ComputeGlowGridsJob job, int length, int batch, JobHandle after)
        {
            if (!Live && LavaLight.NowGrid != null && of.TryGetValue(LavaLight.NowGrid, out _)) OwnPictures(LavaLight.NowGrid); if (!Live || length == 0) return IJobParallelForExtensions.Schedule(job, length, batch, after); var dirty = new List<int>(); var kinds = new List<Look>(); var p = job.lights.GetUnsafePtr(); (float, int, int, int, int) lastKind = default; Look look = null;
            // (which ones: known, unless it is the first time or someone else marked them)
            var ix = LavaLight.NowGrid == null ? null : Read(LavaLight.NowGrid); int known = ix == null ? 0 : ix.dirty.Count; bool some = known > 0 && !ix.unsure && known * 8 < length && LavaLight.NowGrid.hasRunInitially; int until = some ? known : length;
            for (int q = 0; q < until; q++) { int i = some ? ix.At(ix.dirty[q]) : q; if (i < 0 || !p[i].dirty) continue; var kind = Kind(p[i]); if (look == null || kind != lastKind) { if (!looks.TryGetValue(kind, out look)) { if (looks.Count > 4096) looks.Clear(); looks[kind] = look = Learn(p[i]); } lastKind = kind; } dirty.Add(i); kinds.Add(look); } if (ix != null) { ix.dirty.Clear(); ix.unsure = false; }
            if (dirty.Count == 0) return after; var spread = new SpreadJob { job = job, which = dirty.ToArray(), looks = kinds.ToArray(), w = job.mapSize.x, h = job.mapSize.z, ix = ix }; if (dirty.Count <= 12) { after.Complete(); spread.here = true; for (int k = 0; k < dirty.Count; k++) spread.Execute(k); atOnce++; return after; } return IJobParallelForExtensions.Schedule(spread, dirty.Count, 8, after);
        }
        // the first light of a kind: its picture on an empty field by the game's own code, and its colour at every distance. The bits must give the same picture, or this kind stays with the game's code.
        static readonly List<Color32[]> forever = new List<Color32[]>();      // (lights point at these, so they are never thrown away)
        static Look Learn(GlowLight like)
        {
            var look = new Look(); if (!(like.glowRadius > 0f) || like.diameter > 63) return look; int size = like.diameter + 8, at = size / 2; var lights = new NativeList<GlowLight>(1, Allocator.Persistent); var wall = new NativeBitArray(size * size, Allocator.Persistent); var pool = new NativeList<LocalGlowArea>(1, Allocator.Persistent); int n = like.diameter * like.diameter; var area = new LocalGlowArea { inUse = true, colors = new UnsafeList<Color32>(n, Allocator.Persistent, NativeArrayOptions.ClearMemory) }; area.colors.Resize(n, NativeArrayOptions.ClearMemory); pool.Add(area);
            try
            {
                lights.Add(new GlowLight(0, new IntVec3(at, 0, at), like.glowRadius, like.glowColor, like.overlightRadius, like.isCavePlant, 0)); new ComputeGlowGridsJob { lights = lights, lightBlockers = wall, indices = new CellIndices(size, size), glowPool = pool, statePool = GlowGrid.FloodFillerPool.pool, mapSize = new IntVec3(size, 1, size), threadIndex = 0 }.Execute(0); var r = GC.AllocateUninitializedArray<Color32>(n, true); for (int i = 0; i < n; i++) r[i] = area.colors[i]; look.open = r; look.at = (Color32*)Unsafe.AsPointer(ref r[0]); forever.Add(r);
                var steps = LightWalk.For(like.glowRadius); var colours = new Color32[steps.dist.Length]; for (int i = 0; i < colours.Length; i++) colours[i] = ColourAt(like, steps.dist[i]); var mine = new Color32[n]; fixed (Color32* o = mine) LightWalk.Walk(null, 0, 0, 0, 0, like.diameter, steps, colours, o); bool same = true; for (int i = 0; i < n; i++) if (*(uint*)Unsafe.AsPointer(ref mine[i]) != *(uint*)Unsafe.AsPointer(ref r[i])) { same = false; break; } if (same && LightWalk.Direct) { look.steps = steps; look.byStep = colours; }
                return look;
            }
            finally { lights.Dispose(); wall.Dispose(); area.colors.Dispose(); pool.Dispose(); }
        }
        // ComputeGlowGridsJob.SetGlowFromDist
        static Color32 ColourAt(in GlowLight l, int dist)
        {
            float fade = -1f / l.glowRadius, d = dist / 100f; ColorInt c = default; if (d <= l.glowRadius) { float b = 1f / (d * d); c = l.glowColor * Mathf.Lerp(1f + fade * d, b, 0.4f); c.a = 0; } if (c.r <= 0 && c.g <= 0 && c.b <= 0) return default; c.ClampToNonNegative(); c.a = (int)d; c.ProjectToColor32Fast(out Color32 o); return o;
        }
        // a light gets room for a picture of its own when it needs one (a wall in its reach); every other light of its kind points at the same picture
        static Color32* Room(NativeList<LocalGlowArea> pool, int i, int tiles) { var a = pool[i]; if (a.colors.Length < tiles) { a.colors.Resize(tiles, NativeArrayOptions.ClearMemory); pool[i] = a; } return a.colors.Ptr; }
        // back to the game's own way: every light needs its room and its own picture
        internal static void OwnPictures(GlowGrid g) { var o = of.TryGetValue(g, out var m) ? m.index.of : null; var pool = g.glowPool.pool; for (int i = 0; i < g.lights.Length; i++) { var l = g.lights[i]; int k = l.localGlowPoolIndex, n = l.diameter * l.diameter; var to = Room(pool, k, n); if (o != null && k < o.Length && o[k].shared != null) { Buffer.MemoryCopy(o[k].shared, to, n * 4L, n * 4L); o[k].shared = null; } } }
        struct SpreadJob : IJobParallelFor
        {
            public ComputeGlowGridsJob job; public int[] which; public Look[] looks; public int w, h; public bool here; public Index ix;
            public void Execute(int k)
            {
                int i = which[k]; var p = job.lights.GetUnsafePtr(); ref var l = ref p[i]; var look = looks[k]; int x = l.localGlowGridStartPos.x, z = l.localGlowGridStartPos.z, D = l.diameter;
                if (look.steps != null)
                {
                    var wall = job.lightBlockers; ulong* bits = LightWalk.Bits(ref wall); l.dirty = false; bool inside = x >= 0 && z >= 0 && x + D <= w && z + D <= h, clear = inside; for (int r = 0; clear && r < D; r++) clear = LightWalk.Take(bits, (long)(z + r) * w + x, D) == 0;
                    if (clear && ix != null) { ix.of[l.localGlowPoolIndex].shared = look.at; Interlocked.Increment(ref copied); return; } if (ix != null) ix.of[l.localGlowPoolIndex].shared = null; var o = Room(job.glowPool, l.localGlowPoolIndex, D * D);
                    if (clear) { fixed (Color32* from = look.open) Buffer.MemoryCopy(from, o, D * D * 4L, D * D * 4L); Interlocked.Increment(ref copied); return; }
                    new Span<Color32>(o, D * D).Clear(); LightWalk.Walk(bits, x, z, w, h, D, look.steps, look.byStep, o); Interlocked.Increment(ref walked); return;
                }
                Room(job.glowPool, l.localGlowPoolIndex, D * D); if (ix != null) ix.of[l.localGlowPoolIndex].shared = null; var mine = job; mine.threadIndex = here ? 0 : Waylith.Jobs.WaylithJobRuntime.CurrentThreadIndex; mine.Execute(i); Interlocked.Increment(ref slowly);   // (every thread has its own scratch paper; the engine only fills in the number of the thread for its own jobs)
            }
        }
    }

    // The game keeps two colours for every tile: all light, and all light but that of cave plants (so that a cave plant doesn't call its own shine light). They differ only beside a glowing cave plant, and most maps have none: then
    // it is one set of colours under both names. The second one is made when the first cave plant glows. 4 bytes a tile: 196 MB on 7000 x 7000.
    static unsafe class OneColour
    {
        public static long once, split; static bool Wanted => PlaidMod.Settings.speedGlowGrid && AccessTools.Inner(typeof(GlowGrid), "CombineColorsJob") != null;
        // all fixes are switched off in the middle of a game: every map that is open gets what the game's own code expects
        static readonly List<System.WeakReference<GlowGrid>> grids = new List<System.WeakReference<GlowGrid>>();
        public static void GiveUp() { foreach (var w in grids) if (w.TryGetTarget(out var g) && g.accumulatedGlow.IsCreated) { LavaLight.Return(g); if (Same(g)) Split(g); var pool = g.glowPool.pool; for (int i = 0; i < pool.Length; i++) { var a = pool[i]; if (a.colors.Length < 6561) { a.colors.Resize(6561, NativeArrayOptions.ClearMemory); pool[i] = a; } }     // (the game gives every light the same room, and hands a room that is free to any other light)
                if (LightsFast.Leave(g) && g.dirtyCells.IsCreated) { var d = g.dirtyCells; int n = d.Length; for (int i = 0; i < n; i++) d.Set(i, true); g.anyDirtyCell = true; } } grids.Clear(); }
        public static bool Same(GlowGrid g) => g.accumulatedGlow.IsCreated && g.accumulatedGlowNoCavePlants.IsCreated && g.accumulatedGlow.GetUnsafePtr() == g.accumulatedGlowNoCavePlants.GetUnsafePtr();
        public static void Split(GlowGrid g) { var a = g.accumulatedGlow; var b = new NativeArray<Color32>(a.Length, Allocator.Persistent, NativeArrayOptions.UninitializedMemory); Buffer.MemoryCopy(a.GetUnsafePtr(), b.GetUnsafePtr(), a.Length * 4L, a.Length * 4L); g.accumulatedGlowNoCavePlants = b; split++; }
        static NativeArray<Color32> Second(int n, Allocator a, NativeArrayOptions o) => new NativeArray<Color32>(LightsFast.Live ? 1 : n, a, o);
        [HarmonyPatch(typeof(GlowGrid), MethodType.Constructor, typeof(Map))]
        static class Patch_Make
        {
            static bool Prepare() => Wanted;
            // (the second one isn't even asked for)
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
            {
                var l = new List<CodeInstruction>(code); var f = AccessTools.Field(typeof(GlowGrid), "accumulatedGlowNoCavePlants"); var mine = AccessTools.Method(typeof(OneColour), nameof(Second)); int i = l.FindIndex(c => c.opcode == OpCodes.Stfld && Equals(c.operand, f)); if (i > 0 && l[i - 1].opcode == OpCodes.Newobj && l[i - 1].operand is ConstructorInfo k && k.GetParameters() is var p && p.Length == 3 && p[0].ParameterType == typeof(int) && p[1].ParameterType == typeof(Allocator) && p[2].ParameterType == typeof(NativeArrayOptions)) { l[i - 1].opcode = OpCodes.Call; l[i - 1].operand = mine; } return l;
            }
            static void Postfix(GlowGrid __instance) { if (!LightsFast.Live) { if (__instance.accumulatedGlowNoCavePlants.Length != __instance.accumulatedGlow.Length) { __instance.accumulatedGlowNoCavePlants.Dispose(); Split(__instance); } return; } __instance.accumulatedGlowNoCavePlants.Dispose(); __instance.accumulatedGlowNoCavePlants = __instance.accumulatedGlow; once++; grids.RemoveAll(w => !w.TryGetTarget(out var g) || !g.accumulatedGlow.IsCreated); grids.Add(new System.WeakReference<GlowGrid>(__instance)); }
        }
        // (the game gives both back; the same memory must not be given back twice)
        [HarmonyPatch(typeof(GlowGrid), nameof(GlowGrid.Dispose))] static class Patch_End { static bool Prepare() => Wanted; static void Prefix(GlowGrid __instance) { if (Same(__instance)) __instance.accumulatedGlowNoCavePlants = new NativeArray<Color32>(1, Allocator.Persistent, NativeArrayOptions.ClearMemory); } }
    }

    // ---- 6. A light that spreads around walls, as rows of bits. A step to the side costs 100, a diagonal one 141, and there is no diagonal step between two walls: so every distance that can occur is known beforehand
    // (12 tiles: about 60 of them). They are gone through from near to far; all tiles of one distance move on together, four rows at once.
    public static unsafe class LightWalk
    {
        public sealed class Steps { public int[] dist, side, diagonal, wide; }
        static readonly Dictionary<int, Steps> known = new Dictionary<int, Steps>();
        public static Steps For(float radius)
        {
            int limit = Mathf.RoundToInt(radius * 100f); lock (known) { if (known.TryGetValue(limit, out var s)) return s; var all = new List<(int d, int a, int b)>(); for (int b = 0; 100 + 141 * b <= limit || b == 0; b++) for (int a = 0; a == 0 && b == 0 || 100 + 141 * b + 100 * a <= limit; a++) all.Add((100 + 141 * b + 100 * a, a, b)); all.Sort();
                int At(int a, int b) => all.FindIndex(q => q.a == a && q.b == b); s = new Steps { dist = new int[all.Count], side = new int[all.Count], diagonal = new int[all.Count], wide = new int[all.Count] }; for (int i = 0; i < all.Count; i++) { s.dist[i] = all[i].d; s.side[i] = At(all[i].a + 1, all[i].b); s.diagonal[i] = At(all[i].a, all[i].b + 1); s.wide[i] = all[i].a + all[i].b; } return known[limit] = s; }
        }
        // the engine's own bits, read 64 at a time (tried out once; if it doesn't fit, the game's code is used)
        public static readonly bool Direct = Try(); public static ulong* Bits(ref NativeBitArray a) => **(ulong***)Unsafe.AsPointer(ref a);
        static bool Try() { try { var a = new NativeBitArray(300, Allocator.Persistent); try { if (sizeof(NativeBitArray) != 8) return false; for (int i = 0; i < 300; i++) a.Set(i, i * i % 7 < 3); var p = Bits(ref a); for (int i = 0; i < 300; i++) if ((p[i >> 6] >> (i & 63) & 1) != 0 != i * i % 7 < 3) return false; return Take(p, 70, 20) == Take2(ref a, 70, 20); } finally { a.Dispose(); } } catch { return false; } }
        static ulong Take2(ref NativeBitArray a, int i, int n) { ulong v = 0; for (int k = 0; k < n; k++) if (a.IsSet(i + k)) v |= 1UL << k; return v; }
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static ulong Take(ulong* p, long i, int n) { int s = (int)(i & 63); ulong v = p[i >> 6] >> s; if (s + n > 64) v |= p[(i >> 6) + 1] << 64 - s; return v & (1UL << n) - 1; }

        const int Rows = 72; [ThreadStatic] static ulong[] room;
        // x, z: the corner of the area on the map. bits == null: an empty field without end.
        public static void Walk(ulong* bits, int x, int z, int w, int h, int D, Steps s, Color32[] colour, Color32* o)
        {
            int n = s.dist.Length, R = D >> 1; ulong full = (1UL << D) - 1; if (room == null || room.Length < Rows * (n + 7)) room = new ulong[Rows * (n + 7)]; var buf = room; Array.Clear(buf, 0, Rows * (n + 7));
            fixed (ulong* start = buf)
            {
                ulong* wall = start + 4, open = wall + Rows, ne = open + Rows, nw = ne + Rows, se = nw + Rows, sw = se + Rows, seen = sw + Rows, f = seen + Rows;   // (row r of the area is number r + 1; one empty row before and after)
                for (int r = 0; r < D; r++) { ulong v = 0, outside = 0; if (bits != null) { int zz = z + r; if ((uint)zz >= (uint)h) outside = full; else { int a = Math.Max(0, -x), b = Math.Min(D, w - x); if (a >= b) outside = full; else { v = Take(bits, (long)zz * w + x + a, b - a) << a; outside = full & ~((1UL << b) - (1UL << a)); } } } wall[r + 1] = v; open[r + 1] = full & ~v & ~outside; }
                // a tile that is reached by going up and to the right has walls beside that step below it and to the left of it, and so on
                for (int r = 1; r <= D; r++) { ulong left = wall[r] << 1, right = wall[r] >> 1, below = wall[r - 1], above = wall[r + 1]; ne[r] = open[r] & ~(below & left); nw[r] = open[r] & ~(below & right); se[r] = open[r] & ~(above & left); sw[r] = open[r] & ~(above & right); }
                f[R + 1] = 1UL << R;
                for (int k = 0; k < n; k++, f += Rows)
                {
                    int m = s.wide[k], a = R + 1 - m, b = R + 1 + m; ulong any = 0; int rr = a; for (; rr + 3 <= b; rr += 4) { var v = Vector256.AndNot(Vector256.Load(f + rr), Vector256.Load(seen + rr)); v.Store(f + rr); if (v == Vector256<ulong>.Zero) continue; any = 1; (v | Vector256.Load(seen + rr)).Store(seen + rr); } for (; rr <= b; rr++) { ulong v = f[rr] & ~seen[rr]; f[rr] = v; any |= v; seen[rr] |= v; } if (any == 0) continue;
                    var c = colour[k]; for (int r = a; r <= b; r++) for (ulong v = f[r]; v != 0; v &= v - 1) o[(r - 1) * D + BitOperations.TrailingZeroCount(v)] = c;
                    a = Math.Max(a - 1, 1); b = Math.Min(b + 1, D); int side = s.side[k], diagonal = s.diagonal[k];
                    if (side >= 0) { ulong* t = f + (side - k) * Rows; for (rr = a; rr + 3 <= b; rr += 4) { var v = Vector256.Load(f + rr); (Vector256.Load(t + rr) | (v << 1 | v >>> 1 | Vector256.Load(f + rr - 1) | Vector256.Load(f + rr + 1)) & Vector256.Load(open + rr)).Store(t + rr); } for (; rr <= b; rr++) t[rr] |= (f[rr] << 1 | f[rr] >> 1 | f[rr - 1] | f[rr + 1]) & open[rr]; }
                    if (diagonal >= 0) { ulong* t = f + (diagonal - k) * Rows; for (rr = a; rr + 3 <= b; rr += 4) { var d = Vector256.Load(f + rr - 1); var u = Vector256.Load(f + rr + 1); (Vector256.Load(t + rr) | d << 1 & Vector256.Load(ne + rr) | d >>> 1 & Vector256.Load(nw + rr) | u << 1 & Vector256.Load(se + rr) | u >>> 1 & Vector256.Load(sw + rr)).Store(t + rr); } for (; rr <= b; rr++) t[rr] |= f[rr - 1] << 1 & ne[rr] | f[rr - 1] >> 1 & nw[rr] | f[rr + 1] << 1 & se[rr] | f[rr + 1] >> 1 & sw[rr]; }
                }
            }
        }
    }
}
