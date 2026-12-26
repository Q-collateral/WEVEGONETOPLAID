using System;
using System.Collections.Generic;
using System.Diagnostics;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace GoneToPlaid
{
    // How much the surroundings match a believer's ideology (IdeoUtility.GetStyleDominanceFromCellsCenteredOn): every
    // 900 ticks each believer goes through the ~1,950 cells within 24.9 of a spot near them and adds up the style
    // dominance of each floor and thing (plus if it is in their ideology's style, minus if it is in another's).
    // Here each cell's own total is kept, for each ideology, from the first time it is needed, and used again until the
    // cell's things or floor are different (seen by the list's own change counter when it is read). Nothing is worked
    // out where no believer looks. A cell with two or more amounts that aren't zero is not kept but added one amount at
    // a time, as the game does, so rounding is the same; one with a container (its worth depends on what is inside) is
    // not kept either. A kept value is worked out again after 2,500 ticks (a restyled object, a reformed ideology).
    // The first 50 looks and every 100th after are compared with the game's own.
    [HarmonyPatch(typeof(IdeoUtility), nameof(IdeoUtility.GetStyleDominanceFromCellsCenteredOn))]
    public static class StyleTiles
    {
        struct Cell { public float value; public int version; public ushort terrain, when; public byte flags; }
        const byte Known = 1, Special = 2;
        const int Shift = 5, Side = 1 << Shift, MaxAge = 2500 >> 6;
        static Map map; static int sizeX, sizeZ, bw, bn;
        static readonly Dictionary<Ideo, Cell[][]> byIdeo = new Dictionary<Ideo, Cell[][]>();
        static readonly List<Room> rooms = new List<Room>();
        static readonly AccessTools.FieldRef<List<Thing>, int> versionOf = AccessTools.FieldRefAccess<List<Thing>, int>("_version");
        static readonly AccessTools.FieldRef<ThingGrid, List<Thing>[]> listsOf = AccessTools.FieldRefAccess<ThingGrid, List<Thing>[]>("thingGrid");
        delegate float OfThing(Thing t, Ideo ideo);
        static readonly OfThing ofThing = AccessTools.MethodDelegate<OfThing>(AccessTools.Method(typeof(IdeoUtility), "GetStyleDominance"));
        static bool bypass, off; static string offWhy; static int othersChecked = -1; static bool others; static long everLooks;
        public static long looks, cells, scored, special, verified, differences, blocksMade; public static double worst;

        public static void Forget() { map = null; byIdeo.Clear(); rooms.Clear(); }
        public static void ResetCounters() { looks = cells = scored = special = 0; }

        static bool OthersPatchIt()
        {
            int f = Time.frameCount;
            if (othersChecked >= 0 && f - othersChecked < 600) return others;
            othersChecked = f;
            others = Optimizations.OthersPatch(AccessTools.Method(typeof(IdeoUtility), "GetStyleDominance"))
                || Optimizations.OthersPatch(AccessTools.Method(typeof(IdeoUtility), "GetJoinedRooms"))
                || Optimizations.OthersPatch(AccessTools.Method(typeof(IdeoUtility), nameof(IdeoUtility.GetStyleDominanceFromCellsCenteredOn)));
            return others;
        }

        [HarmonyPriority(Priority.Last)]
        static bool Prefix(IntVec3 center, IntVec3 rootCell, Map map, Ideo ideo, ref float __result, bool __runOriginal)
        {
            if (!__runOriginal || bypass || off || !PlaidMod.Settings.speedStyle || map == null || ideo == null || !UnityData.IsInMainThread || OthersPatchIt()) return true;
            if (!rootCell.IsValid || !rootCell.InBounds(map)) return true;
            float r = Look(center, rootCell, map, ideo);
            looks++; everLooks++;
            if (everLooks <= 50 || everLooks % 100 == 0)
            {
                verified++;
                float g;
                bypass = true;
                try { g = IdeoUtility.GetStyleDominanceFromCellsCenteredOn(center, rootCell, map, ideo); } finally { bypass = false; }
                if (g != r)
                {
                    differences++; worst = Math.Max(worst, Math.Abs(g - r));
                    if (Math.Abs(g - r) > 0.001f)
                    {
                        off = true; offWhy = $"at {center}: {r} against the game's {g}";
                        Log.Warning("[Gone to Plaid] Kept style of cells switched off for this session: " + offWhy);
                    }
                    r = g;
                }
            }
            __result = r;
            return false;
        }

        // the floor's amount, as the game adds it
        static float OfFloor(TerrainDef t, Ideo ideo) =>
            ideo.cachedPossibleBuildables.Contains(t) ? t.GetStatValueAbstract(StatDefOf.StyleDominance, null)
            : !t.canGenerateDefaultDesignator ? -t.GetStatValueAbstract(StatDefOf.StyleDominance, null) : 0f;

        static bool Seen(Room r) { for (int k = 0; k < rooms.Count; k++) if (ReferenceEquals(rooms[k], r)) return true; return false; }

        static float Look(IntVec3 center, IntVec3 root, Map m, Ideo ideo)
        {
            if (!ReferenceEquals(m, map))
            {
                byIdeo.Clear();
                map = m; sizeX = m.Size.x; sizeZ = m.Size.z; bw = (sizeX + Side - 1) >> Shift; bn = bw * ((sizeZ + Side - 1) >> Shift);
            }
            var room = root.GetRoom(m);          // also brings the regions up to date
            if (room == null) return 0f;
            if (!byIdeo.TryGetValue(ideo, out var blocks)) byIdeo[ideo] = blocks = new Cell[bn][];
            rooms.Clear(); rooms.Add(room);
            if (room.IsDoorway) foreach (var n in room.FirstRegion.Neighbors) { var q = n.Room; if (q != null && !Seen(q)) rooms.Add(q); }
            var regs = m.regionGrid.DirectGrid; var fog = m.fogGrid; var lists = listsOf(m.thingGrid); var terrain = m.terrainGrid;
            ushort now = (ushort)(Find.TickManager.TicksGame >> 6);
            Region lastRegion = null; bool lastSeen = false;
            var pattern = GenRadial.RadialPattern; int num = GenRadial.NumCellsInRadius(24.9f);
            float sum = 0f; int read = 0;
            for (int k = 0; k < num; k++)
            {
                int x = center.x + pattern[k].x, z = center.z + pattern[k].z;
                if ((uint)x >= (uint)sizeX || (uint)z >= (uint)sizeZ) continue;
                int i = z * sizeX + x;
                var g = regs[i];
                if (g == null) continue;
                if (!ReferenceEquals(g, lastRegion))
                {
                    lastRegion = g;
                    var here = g.valid && ((int)g.type & 15) != 0 ? g.District?.Room : null;
                    lastSeen = here != null && Seen(here);
                }
                if (!lastSeen || fog.IsFogged(i)) continue;
                read++;
                var list = lists[i]; int version = versionOf(list); var td = terrain.TerrainAt(i);
                int b = (z >> Shift) * bw + (x >> Shift);
                var block = blocks[b];
                if (block == null) { block = blocks[b] = new Cell[Side * Side]; blocksMade++; }
                ref Cell e = ref block[((z & (Side - 1)) << Shift) | (x & (Side - 1))];
                if (e.flags == 0 || e.version != version || e.terrain != td.shortHash || (ushort)(now - e.when) > MaxAge)
                {
                    scored++;
                    float total = OfFloor(td, ideo); int amounts = total != 0f ? 1 : 0; bool sp = false;
                    for (int t = 0; t < list.Count; t++)
                    {
                        var th = list[t];
                        if (th is ThingWithComps && th.TryGetComp<CompThingContainer>() != null) { sp = true; break; }
                        float v = ofThing(th, ideo);
                        if (v != 0f) { total += v; amounts++; }
                    }
                    if (amounts > 1) sp = true;
                    e.value = sp ? 0f : total; e.flags = sp ? (byte)(Known | Special) : Known;
                    e.version = version; e.terrain = td.shortHash; e.when = now;
                }
                if ((e.flags & Special) != 0)
                {
                    special++;
                    sum += OfFloor(td, ideo);
                    for (int t = 0; t < list.Count; t++) sum += ofThing(list[t], ideo);
                }
                else sum += e.value;
            }
            rooms.Clear();
            cells += read;
            return sum;
        }

        public static string Describe() => $"style around believers from kept cells {looks:N0} looks ({cells:N0} cells read, {scored:N0} worked out, {special:N0} added the game's way), {blocksMade:N0} blocks of cells kept ({blocksMade * 16 / 1024.0:0.0} MB), {verified:N0} compared with the game's, {differences} differences (largest {worst:0.######})" + (off ? " (switched off: " + offWhy + ")" : "");
    }
}

namespace GoneToPlaid.Benchmark
{
    // times every style look, with the optimizations on or off
    [HarmonyPatch(typeof(IdeoUtility), nameof(IdeoUtility.GetStyleDominanceFromCellsCenteredOn)), BenchOnly]
    static class StyleTiming
    {
        public static long calls, ticks; static int depth;
        public static void Reset() { calls = ticks = 0; depth = 0; StyleTiles.ResetCounters(); }
        [HarmonyPriority(Priority.First)]
        static void Prefix(out long __state) => __state = depth++ == 0 ? Stopwatch.GetTimestamp() : 0;
        [HarmonyPriority(Priority.Last)]
        static void Postfix(long __state) { depth--; if (__state != 0) { calls++; ticks += Stopwatch.GetTimestamp() - __state; } }
        public static double Us => calls == 0 ? 0 : ticks * 1e6 / Stopwatch.Frequency / calls;
        public static double UsPerTick(long gameTicks) => ticks * 1e6 / Stopwatch.Frequency / Math.Max(1, gameTicks);
    }
}
