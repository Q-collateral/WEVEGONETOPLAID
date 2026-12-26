using System;
using System.Collections.Generic;
using System.Diagnostics;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace GoneToPlaid
{
    // How pretty a colonist's surroundings are (BeautyUtility.AverageBeautyPerceptible): the game walks the 241 cells
    // around them, finds each one's room, adds up the beauty stat of every thing there, and divides by the cells seen.
    // Here each cell's own beauty is kept the first time it is needed, and used again for every colonist until something
    // it depends on is different. That is looked at when it is read, not when it changes: the cell's list of things (by
    // the list's own change counter), floor, roof, pollution, indoors or outdoors, and whether its storage hides what is
    // in it. Nothing is worked out where no colonist is. Cells holding something bigger than one cell (the game counts
    // it once per look) or a container whose beauty depends on what is inside are left to the game's own code. A kept
    // value is worked out again after 2,500 ticks in any case. The cells are added in the game's order, so the sum is
    // the same to the last bit. The first 200 looks and every 500th after are compared with the game's own.
    [HarmonyPatch(typeof(BeautyUtility), nameof(BeautyUtility.AverageBeautyPerceptible))]
    public static class BeautyTiles
    {
        struct Cell { public float value; public int version, since; public ushort terrain, when; public byte flags; }
        const byte Known = 1, Special = 2, Outdoors = 4, Roofed = 8, Polluted = 16, Hides = 32, Content = 64;      // Content: how pretty it is depends on what is inside
        const int Shift = 5, Side = 1 << Shift, MaxAge = 2500 >> 6;
        static Map map; static int sizeX, sizeZ, bw; static Cell[][] blocks;
        static readonly HashSet<Thing> counted = new HashSet<Thing>();
        static readonly List<Room> rooms = new List<Room>();
        static readonly AccessTools.FieldRef<List<Thing>, int> versionOf = AccessTools.FieldRefAccess<List<Thing>, int>("_version");
        static readonly AccessTools.FieldRef<ThingGrid, List<Thing>[]> listsOf = AccessTools.FieldRefAccess<ThingGrid, List<Thing>[]>("thingGrid");
        // a whole look from one tile: it holds while nothing changed around there, the regions seen belong to the same rooms, and those are as open as before
        public sealed class Memo { public int since, rooms, n; public ushort when; public float result; public Region[] regs = new Region[8]; public Room[] room = new Room[8]; public bool[] open = new bool[8]; }
        static readonly Memo note = new Memo(); public static long memoHits, quick;
        static bool Holds(Memo m, MapChanges.State s, IntVec3 c, ushort now)
        {
            if ((ushort)(now - m.when) > MaxAge || !MapChanges.Same(s, MapChanges.Looks, c.x - 9, c.z - 9, c.x + 9, c.z + 9, m.since) || !MapChanges.Same(s, MapChanges.Ways, c.x - 10, c.z - 10, c.x + 10, c.z + 10, m.since)) return false;
            bool same = m.rooms == s.rooms; Room was = null; for (int k = 0; k < m.n; k++) { var r = m.room[k]; if (!same && !ReferenceEquals(m.regs[k].District?.Room, r)) return false; if (!ReferenceEquals(r, was)) { was = r; if (r != null && r.PsychologicallyOutdoors != m.open[k]) return false; } } m.rooms = s.rooms; return true;
        }
        public static bool Every; static bool bypass, off; static string offWhy; static int othersChecked = -1; static bool others;
        static long everLooks;
        public static long looks, cells, scored, special, verified, differences, blocksMade; public static double worst;

        public static void Forget() { map = null; blocks = null; counted.Clear(); rooms.Clear(); }
        public static void ResetCounters() { looks = cells = scored = special = memoHits = quick = 0; }

        static bool OthersPatchIt()
        {
            int f = Time.frameCount;
            if (othersChecked >= 0 && f - othersChecked < 600) return others;
            othersChecked = f;
            others = Optimizations.OthersPatch(AccessTools.Method(typeof(BeautyUtility), nameof(BeautyUtility.CellBeauty)), ModCompat.For.Beauty)
                || Optimizations.OthersPatch(AccessTools.Method(typeof(BeautyUtility), nameof(BeautyUtility.FillBeautyRelevantCells)), ModCompat.For.Beauty)
                || Optimizations.OthersPatch(AccessTools.Method(typeof(BeautyUtility), nameof(BeautyUtility.AverageBeautyPerceptible)), ModCompat.For.Beauty);
            return others;
        }

        [HarmonyPriority(Priority.Last)]
        static bool Prefix(IntVec3 root, Map map, ref float __result, bool __runOriginal)
        {
            if (!__runOriginal || bypass || off || !PlaidMod.Settings.speedBeauty || map == null || !UnityData.IsInMainThread || OthersPatchIt() || ModCompat.OwnBeauty(map)) return true;
            if (!root.IsValid || !root.InBounds(map)) return true;
            float r = Look(root, map);
            looks++; everLooks++;
            if (everLooks <= 200 || everLooks % 500 == 0 || Every)
            {
                verified++;
                float g;
                bypass = true;
                try { g = BeautyUtility.AverageBeautyPerceptible(root, map); } finally { bypass = false; }
                if (g != r)
                {
                    differences++; worst = Math.Max(worst, Math.Abs(g - r));
                    if (Math.Abs(g - r) > 0.001f)
                    {
                        off = true; offWhy = $"at {root}: {r} against the game's {g}";
                        Log.Warning("[Gone to Plaid] Kept beauty of cells switched off for this session: " + offWhy);
                    }
                    r = g;
                }
            }
            __result = r;
            return false;
        }

        static Room RoomOf(Region[] regs, int i)
        {
            var g = regs[i];
            return g != null && g.valid && ((int)g.type & 15) != 0 ? g.District?.Room : null;
        }
        static bool Seen(Room r) { for (int k = 0; k < rooms.Count; k++) if (ReferenceEquals(rooms[k], r)) return true; return false; }

        static float Look(IntVec3 root, Map m)
        {
            if (!ReferenceEquals(m, map) || blocks == null)
            {
                map = m; sizeX = m.Size.x; sizeZ = m.Size.z; bw = (sizeX + Side - 1) >> Shift;
                blocks = new Cell[bw * ((sizeZ + Side - 1) >> Shift)][];
            }
            var room = root.GetRoom(m);          // also brings the regions up to date
            if (room == null) return 0f;
            var ch = MapWork.Has(MapWork.Near) ? MapChanges.Of(m) : null; ushort now = (ushort)(Find.TickManager.TicksGame >> 6); if (ch != null && ch.beauty.TryGetValue(root, out var memo)) { if (Holds(memo, ch, root, now)) { memoHits++; return memo.result; } } else memo = null;
            int stamp = ch?.now ?? 0; bool keep = ch != null; int age = 0; note.n = 0; Region lastReg = null; Room lastHere = null; bool lastSeen = false;
            rooms.Clear(); rooms.Add(room);
            if (room.IsDoorway) foreach (var n in room.FirstRegion.Neighbors) { var q = n.Room; if (q != null && !Seen(q)) rooms.Add(q); }
            var regs = m.regionGrid.DirectGrid; var fog = m.fogGrid; var lists = listsOf(m.thingGrid);
            var terrain = m.terrainGrid; var roofs = m.roofGrid; var storage = m.haulDestinationManager;
            bool biotech = ModsConfig.BiotechActive;
            Room lastRoom = null; bool lastOutdoors = true;
            var pattern = GenRadial.RadialPattern; int num = BeautyUtility.SampleNumCells_Beauty;
            float sum = 0f; int n2 = 0;
            counted.Clear();
            for (int k = 0; k < num; k++)
            {
                int x = root.x + pattern[k].x, z = root.z + pattern[k].z;
                if ((uint)x >= (uint)sizeX || (uint)z >= (uint)sizeZ) continue;
                int i = z * sizeX + x;
                if (fog.IsFogged(i)) { keep = false; continue; }
                Room here; bool seen; var reg = regs[i]; if (reg != null && ReferenceEquals(reg, lastReg)) { here = lastHere; seen = lastSeen; } else { here = RoomOf(regs, i); seen = here != null && Seen(here); if (reg != null) { lastReg = reg; lastHere = here; lastSeen = seen; if (keep) keep = Note(reg, here); } }
                if (!seen)
                {
                    bool next = false;
                    for (int dz = -1; dz <= 1 && !next; dz++)
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int ax = x + dx, az = z + dz;
                            if ((dx | dz) == 0 || (uint)ax >= (uint)sizeX || (uint)az >= (uint)sizeZ) continue;
                            var q = RoomOf(regs, az * sizeX + ax); if (keep && regs[az * sizeX + ax] is Region rq) keep = Note(rq, q);
                            if (q != null && Seen(q)) { next = true; break; }
                        }
                    if (!next) continue;
                }
                var c = new IntVec3(x, 0, z);
                int b = (z >> Shift) * bw + (x >> Shift); var block = blocks[b];
                if (ch != null && block != null)
                {
                    ref Cell q = ref block[((z & (Side - 1)) << Shift) | (x & (Side - 1))]; if ((q.flags & (Known | Special)) == Known && q.since != 0 && ch.at[MapChanges.Looks][(z >> 3) * ch.bw + (x >> 3)] <= q.since && (ushort)(now - q.when) <= MaxAge)
                    {
                        bool o = here == null; if (!o) { if (!ReferenceEquals(here, lastRoom)) { lastRoom = here; lastOutdoors = here.PsychologicallyOutdoors; } o = lastOutdoors; }
                        if (o == ((q.flags & Outdoors) != 0)) { quick++; age = Math.Max(age, (ushort)(now - q.when)); sum += q.value; n2++; continue; }
                    }
                }
                byte f = Known;
                if (here == null) f |= Outdoors;
                else { if (!ReferenceEquals(here, lastRoom)) { lastRoom = here; lastOutdoors = here.PsychologicallyOutdoors; } if (lastOutdoors) f |= Outdoors; }
                if (roofs.Roofed(i)) f |= Roofed;
                if (biotech && c.IsPolluted(m)) f |= Polluted;
                var sg = storage.SlotGroupAt(c);
                if (sg != null && sg.parent.IgnoreStoredThingsBeauty) f |= Hides;
                var list = lists[i]; int version = versionOf(list); ushort floor = terrain.TerrainAt(i).shortHash;      // (its number can be that of another floor, if a mod brings its own sort of floors)
                if (block == null) { block = blocks[b] = new Cell[Side * Side]; blocksMade++; }
                ref Cell e = ref block[((z & (Side - 1)) << Shift) | (x & (Side - 1))];
                if ((e.flags & ~(Special | Content)) != f || e.version != version || e.terrain != floor || (ushort)(now - e.when) > MaxAge)
                {
                    scored++;
                    bool sp = false, inside = false;
                    for (int t = 0; t < list.Count; t++)
                    {
                        var th = list[t];
                        if (BeautyUtility.BeautyRelevant(th.def.category) && (th.def.size.x != 1 || th.def.size.z != 1 || th is IBeautyContainer)) { sp = true; inside |= th is IBeautyContainer; }
                    }
                    e.value = sp ? 0f : BeautyUtility.CellBeauty(c, m, null);
                    e.flags = sp ? (byte)(f | Special | (inside ? Content : 0)) : f; e.version = version; e.terrain = floor; e.when = now;
                }
                e.since = stamp; age = Math.Max(age, (ushort)(now - e.when)); if ((e.flags & Content) != 0) keep = false;
                if ((e.flags & Special) != 0) { special++; sum += BeautyUtility.CellBeauty(c, m, counted); }
                else sum += e.value;
                n2++;
            }
            counted.Clear(); rooms.Clear();
            cells += n2;
            float all = n2 == 0 ? 0f : sum / n2;
            if (keep) { if (memo == null) { if (ch.beauty.Count > 20000) ch.beauty.Clear(); ch.beauty[root] = memo = new Memo(); } memo.since = stamp; memo.rooms = ch.rooms; memo.when = (ushort)(now - age); memo.result = all; memo.n = note.n; if (memo.regs.Length < note.n) { memo.regs = new Region[note.regs.Length]; memo.room = new Room[note.regs.Length]; memo.open = new bool[note.regs.Length]; } for (int k = 0; k < note.n; k++) { memo.regs[k] = note.regs[k]; memo.room[k] = note.room[k]; memo.open[k] = note.room[k] != null && note.room[k].PsychologicallyOutdoors; } }
            return all;
        }
        static bool Note(Region r, Room room) { for (int k = note.n - 1; k >= 0; k--) if (ReferenceEquals(note.regs[k], r)) return true; if (note.n == 32) return false; if (note.n == note.regs.Length) { Array.Resize(ref note.regs, note.n * 2); Array.Resize(ref note.room, note.n * 2); } note.regs[note.n] = r; note.room[note.n++] = room; return true; }

        public static string Describe() => $"beauty around colonists from kept cells {looks:N0} looks ({memoHits:N0} as before, {cells:N0} cells read, {quick:N0} of them unchanged, {scored:N0} worked out, {special:N0} left to the game), {blocksMade:N0} blocks of cells kept ({blocksMade * 16 / 1024.0:0.0} MB), {verified:N0} compared with the game's, {differences} differences (largest {worst:0.######})" + (off ? " (switched off: " + offWhy + ")" : "");
    }
}

namespace GoneToPlaid.Benchmark
{
    // times every beauty look, with the optimizations on or off
    [HarmonyPatch(typeof(BeautyUtility), nameof(BeautyUtility.AverageBeautyPerceptible)), BenchOnly]
    static class BeautyTiming
    {
        public static long calls, ticks; static int depth;
        public static void Reset() { calls = ticks = 0; depth = 0; BeautyTiles.ResetCounters(); }
        [HarmonyPriority(Priority.First)]
        static void Prefix(out long __state) => __state = depth++ == 0 ? Stopwatch.GetTimestamp() : 0;
        [HarmonyPriority(Priority.Last)]
        static void Postfix(long __state) { depth--; if (__state != 0) { calls++; ticks += Stopwatch.GetTimestamp() - __state; } }
        public static double Us => calls == 0 ? 0 : ticks * 1e6 / Stopwatch.Frequency / calls;
        public static double UsPerTick(long gameTicks) => ticks * 1e6 / Stopwatch.Frequency / Math.Max(1, gameTicks);
    }
}
