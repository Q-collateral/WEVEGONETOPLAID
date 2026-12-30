using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace GoneToPlaid
{
    // Rock inside of rock.
    // On a map with floors under the ground nearly all of the tiles are rock with rock all around it: 23 million of them, and 98 of 100 can't be seen or reached by anybody. The game makes a thing of its own for each (312 bytes),
    // with a list of its own (72 bytes) and an entry in several lists of the map. The only things that differ from one to the next are where it is and its number.
    // Here all buried rocks of a kind are one single thing, which stands on every one of those tiles. The grids of the map ("what is built here?", "what lies here?") point to it as they point to any other rock, so whoever looks at a tile finds
    // the right kind of rock there, and finds it at that tile: it is told where it is each time somebody looks it up.
    // It becomes a thing of its own, with the number it would have had, as soon as
    //  - one of the eight tiles around it is no longer rock (then somebody could stand beside it), or
    //  - somebody does something to it: hurts it, takes it away, puts something on its tile, picks it.
    public sealed class BuriedRock : Mineable
    {
        internal Buried.Of of; internal int kind; internal Mineable like; internal BuriedList list; internal bool asked; internal ushort hash;
        Mineable Own() => Buried.Own(this);
        public override void Destroy(DestroyMode mode = DestroyMode.Vanish) => Own()?.Destroy(mode);
        public override void DeSpawn(DestroyMode mode = DestroyMode.Vanish) => Own()?.DeSpawn(mode);
        public override void Kill(DamageInfo? dinfo = null, Hediff exactCulprit = null) => Own()?.Kill(dinfo, exactCulprit);
        public override void PreApplyDamage(ref DamageInfo dinfo, out bool absorbed) { absorbed = true; Own()?.TakeDamage(dinfo); }
        public override int HitPoints { get => hitPointsInt; set { if (value != hitPointsInt && of != null) { var o = Own(); if (o != null) o.HitPoints = value; } else hitPointsInt = value; } }
        public override void SetFaction(Faction newFaction, Pawn recruiter = null) => Own()?.SetFaction(newFaction, recruiter);
        public override void ExposeData() => Log.ErrorOnce("[Gone to Plaid] A buried rock was about to be saved as a thing of its own (" + def?.defName + "). Please report this.", 771204);
    }
    public sealed class BuriedList : List<Thing> { public readonly BuriedRock rock; public BuriedList(BuriedRock r) : base(1) { rock = r; Add(r); } }

    public static unsafe class Buried
    {
        public static bool On; public static int Big = 4_000_000; public static long buried, owned, handed, twice; public static double buryMs; public static string First = "";
        // who may tell a buried rock where it is: the thread that plays, or the one that makes a map. Others only want to know what kind it is
        internal static int owner = Environment.CurrentManagedThreadId; static bool any;

        public sealed class Of
        {
            public Map map; public int w; public readonly Dictionary<ThingDef, BuriedRock> rocks = new Dictionary<ThingDef, BuriedRock>(); public long count;
            // the numbers the buried rocks would have: of each part that was put down at once the first number of each row, and which tiles had one. Those from elsewhere are noted one by one
            public sealed class Part { public int z0, z1; public int[] row; public ulong[] has; }
            public readonly List<Part> parts = new List<Part>(); public readonly Dictionary<int, int> odd = new Dictionary<int, int>();
            // (a sheet of rock is put down: the numbers go along the rows)
            internal void Numbers(byte[] kind, Func<int, bool> ok, List<Thing>[] lists, int[] per, int first)
            {
                int h = per.Length - 1, a = 0, b = h; while (a < h && per[a + 1] == 0) a++; while (b > a && per[b - 1] == per[h]) b--; var good = new bool[256]; for (int k = 1; k < 256; k++) good[k] = k <= RocksFast.Kinds_ && ok(k); var p = new Part { z0 = a, z1 = b, row = new int[b - a], has = new ulong[((b - a) * w + 63) >> 6] };
                WorkScheduler.For(b - a, 16, (x, y) => { for (int z = x; z < y; z++) { p.row[z] = first + per[z + a]; int n = per[z + a + 1] - per[z + a]; if (n == 0) continue; for (int i = (z + a) * w, q = z * w, e = i + w; i < e; i++, q++) { int k = kind[i]; if (k != 0 && good[k] && lists[i].Count == 0) System.Threading.Interlocked.Or(ref p.has[q >> 6], 1UL << (q & 63)); } } }); parts.Add(p);
            }
            public int Number(int i)
            {
                if (odd.Remove(i, out int n)) return n; int z = i / w; for (int k = parts.Count - 1; k >= 0; k--)
                {
                    var p = parts[k]; if (z < p.z0 || z >= p.z1) continue; int a = (z - p.z0) * w, b = i - p.z0 * w; if ((p.has[b >> 6] >> (b & 63) & 1) == 0) continue; int q = p.row[z - p.z0]; int s = a >> 6, e = b >> 6; if (s == e) return q + BitOperations.PopCount(p.has[s] >> (a & 63) << (a & 63) & (1UL << (b & 63)) - 1);
                    q += BitOperations.PopCount(p.has[s] >> (a & 63)); for (int j = s + 1; j < e; j++) q += BitOperations.PopCount(p.has[j]); return q + BitOperations.PopCount(p.has[e] & (1UL << (b & 63)) - 1);
                }
                return Find.UniqueIDsManager.GetNextThingID();
            }
        }
        static readonly ConditionalWeakTable<Map, Of> maps = new ConditionalWeakTable<Map, Of>();
        public static Of For(Map m, bool make = false) { if (m == null) return null; if (maps.TryGetValue(m, out var o)) return o; if (!make) return null; o = new Of { map = m, w = m.Size.x }; maps.Add(m, o); any = true; return o; }

        // a kind of rock that has nothing of its own beyond where it is
        public static bool Can(ThingDef d) => RocksFast.Ordinary(d) && d.building != null && d.building.isNaturalRock && d.Fillage == FillCategory.Full && d.saveCompressible && !ModCompat.OneByOne(d) && d.graphicData?.graphicClass != typeof(Graphic_Random);
        internal static BuriedRock Of_(Of o, ThingDef d, Mineable real)
        {
            if (o.rocks.TryGetValue(d, out var r)) return r; r = new BuriedRock(); foreach (var f in fields) f.SetValue(r, f.GetValue(real)); r.like = (Mineable)RocksFast.clone(real); r.graphicInt = null; r.styleGraphicInt = null; r.thingIDNumber = -1000 - o.rocks.Count; r.list = new BuriedList(r); r.of = o; o.rocks[d] = r; return r;
        }
        static readonly FieldInfo[] fields = Fields(typeof(Mineable)); static FieldInfo[] Fields(Type t) { var l = new List<FieldInfo>(); for (; t != null && t != typeof(object); t = t.BaseType) l.AddRange(t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)); return l.ToArray(); }

        // ---------------------------------------------------------------- rock that is only on paper yet: a sheet with a kind for each tile
        // which of it is deep inside, and how many things of their own there are before each row
        internal static ulong[] Deep(Map m, byte[] kind, int w, int h, Func<int, bool> may, int[] per, out int[] own, out int all)
        {
            // (a smaller map has too few for it to matter)
            if (w * h < Big) { own = per; all = per[h]; return null; }
            var can = new bool[256]; for (int k = 1; k < 256; k++) can[k] = k <= RocksFast.Kinds_ && may(k); var lists = m.thingGrid.thingGrid; var deep = new ulong[(w * h + 63) >> 6]; var o = new int[h + 1]; WorkScheduler.For(h, 16, (a, b) =>
            {
                for (int z = a; z < b; z++) { int c = per[z + 1] - per[z]; if (c > 2 && z > 0 && z < h - 1) for (int x = 1, i = z * w + 1; x < w - 1; x++, i++) { int k = kind[i]; if (k == 0 || !can[k] || kind[i - 1] == 0 || kind[i + 1] == 0 || kind[i - w] == 0 || kind[i + w] == 0 || kind[i - w - 1] == 0 || kind[i - w + 1] == 0 || kind[i + w - 1] == 0 || kind[i + w + 1] == 0 || lists[i].Count != 0) continue; System.Threading.Interlocked.Or(ref deep[i >> 6], 1UL << (i & 63)); c--; } o[z + 1] = c; }
            }); for (int z = 0; z < h; z++) o[z + 1] += o[z]; own = o; all = o[h]; if (all == per[h]) { own = per; return null; } return deep;
        }

        // ---------------------------------------------------------------- a thing of its own again
        public static Mineable Own(BuriedRock r)
        {
            var o = r.of; int i = r.positionInt.z * o.w + r.positionInt.x; var t = At(o, i); if (t != null) return t;
            // asked for a second time at the same tile: somebody took several of them from the map first and looks at them one by one now
            twice++; if (First == "") { First = Environment.StackTrace; Log.Warning("[Gone to Plaid] A buried rock (" + r.def.defName + ") was asked for twice at " + r.positionInt + ". Please report this.\n" + First); } if (twice > 1000 && (twice & 1023) == 0) throw new InvalidOperationException("a buried rock is asked for again and again"); return null;
        }
        public static Mineable At(Of o, int i)
        {
            var m = o.map; var ed = m.edificeGrid.innerArray; if ((uint)i >= (uint)ed.Length) return null; var lists = m.thingGrid.thingGrid; var r = ed[i] as BuriedRock ?? (lists[i] as BuriedList)?.rock; if (r == null) return null; var t = (Mineable)RocksFast.clone(r.like); t.thingIDNumber = o.Number(i); t.positionInt = new IntVec3(i % o.w, 0, i / o.w); t.mapIndexOrState = r.mapIndexOrState; t.holdingOwner = m.spawnedThings;
            if (lists[i] is BuriedList) lists[i] = new List<Thing>(1) { t }; else { int k = lists[i].IndexOf(r); if (k >= 0) lists[i][k] = t; } if (ReferenceEquals(ed[i], r)) ed[i] = t; var cover = m.coverGrid?.innerArray; if (cover != null && ReferenceEquals(cover[i], r)) cover[i] = t;
            PlantsFast.InnerOf((ThingOwner<Thing>)m.spawnedThings).Add(t); m.listerThings.Add(t); o.count--; owned++; return t;
        }
        // the tiles around something that was taken away
        internal static void Around(Map m, CellRect r)
        {
            var o = For(m); if (o == null || o.count == 0) return; int w = o.w, h = m.Size.z; var ed = m.edificeGrid.innerArray; for (int z = Math.Max(0, r.minZ - 1); z <= Math.Min(h - 1, r.maxZ + 1); z++) for (int x = Math.Max(0, r.minX - 1); x <= Math.Min(w - 1, r.maxX + 1); x++) if (ed[z * w + x] is BuriedRock) At(o, z * w + x);
        }
        public static void Open(Map m, IntVec3 c) { if (!any) return; var o = For(m); if (o == null || o.count == 0 || !c.InBounds(m)) return; At(o, c.z * o.w + c.x); }
        // (somebody is about to work on all rock of a map)
        public static void OpenAll(Map m, bool[] rows = null) { var o = For(m); if (o == null || o.count == 0) return; int n = m.cellIndices.NumGridCells; var l = m.thingGrid.thingGrid; for (int i = 0; i < n && o.count > 0; i++) if (l[i] is BuriedList && (rows == null || rows[i / o.w])) At(o, i); }

        // ---------------------------------------------------------------- rocks that are there already
        // which tiles have rock on all sides: 1 a rock that can be one of the shared ones, 2 any other rock
        public static int BuryAll(Map m, string why = "")
        {
            if (!On || !(m?.spawnedThings is ThingOwner<Thing> owner)) return 0; long t0 = Stopwatch.GetTimestamp(); int w = m.Size.x, h = m.Size.z, n = w * h; var ed = m.edificeGrid.innerArray; var lists = m.thingGrid.thingGrid; var cover = m.coverGrid?.innerArray; int defs = DefDatabase<ThingDef>.DefCount; var can = new byte[defs + 1]; foreach (var d in DefDatabase<ThingDef>.AllDefsListForReading) if (d.building != null && d.building.isNaturalRock && d.passability == Traversability.Impassable && d.Fillage == FillCategory.Full) can[d.index] = (byte)(Can(d) ? 1 : 2);
            var s = new byte[n]; WorkScheduler.For(h, 16, (a, b) => { for (int i = a * w; i < b * w; i++) { var e = ed[i]; if (e == null) continue; int k = can[e.def.index]; if (k == 0) continue; if (k == 1 && (e.GetType() != typeof(Mineable) || lists[i].Count != 1 || !ReferenceEquals(lists[i][0], e) || !Plain((Mineable)e))) k = 2; s[i] = (byte)k; } });
            var go = new ulong[(n + 63) >> 6]; int all = 0; WorkScheduler.For(h, 16 * 4, (a, b) => { int c = 0; for (int z = Math.Max(1, a); z < Math.Min(h - 1, b); z++) for (int x = 1, i = z * w + 1; x < w - 1; x++, i++) { if (s[i] != 1 || s[i - 1] == 0 || s[i + 1] == 0 || s[i - w] == 0 || s[i + w] == 0 || s[i - w - 1] == 0 || s[i - w + 1] == 0 || s[i + w - 1] == 0 || s[i + w + 1] == 0) continue; System.Threading.Interlocked.Or(ref go[i >> 6], 1UL << (i & 63)); c++; } System.Threading.Interlocked.Add(ref all, c); }); if (all < 256 || n < Big) return 0;
            var o = For(m, true); var kinds = new Dictionary<ThingDef, int>(); for (int k = 0; k < go.Length; k++) { ulong v = go[k]; while (v != 0) { int i = k << 6 | BitOperations.TrailingZeroCount(v); v &= v - 1; var e = (Mineable)ed[i]; Of_(o, e.def, e); kinds[e.def] = kinds.TryGetValue(e.def, out int q) ? q + 1 : 1; } }
            // their numbers: nearly always one after the other along a row
            var p = new Of.Part { z0 = 0, z1 = h, row = new int[h], has = new ulong[(n + 63) >> 6] }; for (int z = 0; z < h; z++) { int c = 0; bool some = false; for (int i = z * w, e = i + w; i < e; i++) { if (!(ed[i] is Mineable t) || t is BuriedRock) continue; if (!some) { some = true; p.row[z] = t.thingIDNumber; } if (t.thingIDNumber == p.row[z] + c) { p.has[i >> 6] |= 1UL << (i & 63); c++; } else if ((go[i >> 6] >> (i & 63) & 1) != 0) o.odd[i] = t.thingIDNumber; } }
            o.parts.Add(p);
            bool Goes(Thing t) { if (t.GetType() != typeof(Mineable)) return false; int i = t.positionInt.z * w + t.positionInt.x; return (uint)i < (uint)n && (go[i >> 6] >> (i & 63) & 1) != 0 && ReferenceEquals(ed[i], t); }
            void Less(List<Thing> l) { if (l == null || l.Count == 0) return; var a = CollectionsMarshal.AsSpan(l); int k = 0; for (int i = 0; i < a.Length; i++) { var t = a[i]; if (!Goes(t)) a[k++] = t; } if (k == a.Length) return; l.RemoveRange(k, l.Count - k); l.TrimExcess(); }
            var lt = m.listerThings; Less(PlantsFast.InnerOf(owner)); foreach (var kv in kinds) { Less(lt.listsByDef[kv.Key]); if (lt.thingListChangedCallbacks?.onThingRemoved is { } told) for (int k = 0; k < go.Length; k++) { ulong v = go[k]; while (v != 0) { int i = k << 6 | BitOperations.TrailingZeroCount(v); v &= v - 1; if (ed[i].def == kv.Key) told(ed[i]); } } } foreach (var g in ThingListGroupHelper.AllGroups) { int c = 0; foreach (var kv in kinds) if (ThingListGroupHelper.Includes(g, kv.Key)) c += kv.Value; if (c == 0) continue; Less(lt.listsByGroup[(int)g]); lt.stateHashByGroup[(int)g] += c; }
            for (int k = 0; k < go.Length; k++) { ulong v = go[k]; while (v != 0) { int i = k << 6 | BitOperations.TrailingZeroCount(v); v &= v - 1; var e = (Mineable)ed[i]; var r = o.rocks[e.def]; r.positionInt = e.positionInt; lists[i] = r.list; ed[i] = r; if (cover != null && ReferenceEquals(cover[i], e)) cover[i] = r; e.mapIndexOrState = -2; e.holdingOwner = null; } }
            o.count += all; buried += all; ThingTypeIndex.InvalidateAll(); buryMs += (Stopwatch.GetTimestamp() - t0) * 1e3 / Stopwatch.Frequency; return all;
        }
        static readonly AccessTools.FieldRef<Mineable, float> yieldOf = AccessTools.FieldRefAccess<Mineable, float>("yieldPct");
        static bool Plain(Mineable t) => t.comps == null && t.questTags == null && t.hitPointsInt == t.MaxHitPoints && t.factionInt == null && t.stuffInt == null && yieldOf(t) == 0f && t.rotationInt.AsInt == 0 && t.overrideGraphicIndex == null && t.canChangeTerrainOnDestroyed;

        // ---------------------------------------------------------------- saves
        // would the game write it down as "this kind of rock", and nothing else? (another mod may say no)
        internal static bool Saves(Map m, Thing t)
        {
            var had = m.compressor; var lent = new List<MapFileCompressor>(); try { if (had == null) m.compressor = new MapFileCompressor(m); foreach (var o in Find.Maps.Append(m)) if (o.compressor is { compressibilityDecider: null } z) { z.compressibilityDecider = new CompressibilityDecider(o); lent.Add(z); } return t.IsSaveCompressible(); }
            catch (Exception e) { if (First == "") Log.Warning("[Gone to Plaid] " + t + " isn't buried: " + (First = e.Message)); return false; } finally { foreach (var z in lent) z.compressibilityDecider = null; m.compressor = had; }
        }
        [HarmonyPatch(typeof(CompressibilityDecider), nameof(CompressibilityDecider.DetermineReferences))]
        static class Patch_Saves { static bool Prepare() => On; static void Prefix() { if (any) foreach (var m in Find.Maps) if (For(m) is { } o) foreach (var r in o.rocks.Values) r.asked = false; } }
        // asked once for each kind
        [HarmonyPatch(typeof(MapFileCompressor), "HashValueForSquare")]
        static class Patch_Hash
        {
            static bool Prepare() => On; static bool Prefix(MapFileCompressor __instance, IntVec3 __0, ref ushort __result)
            {
                if (!any || !(mapOf(__instance).thingGrid.thingGrid[__0.z * mapOf(__instance).Size.x + __0.x] is BuriedList l)) return true; var r = l.rock; if (!r.asked) { r.positionInt = __0; r.asked = true; r.hash = r.IsSaveCompressible() ? r.def.shortHash : (ushort)0; if (r.hash == 0) { Log.Error("[Gone to Plaid] Buried rock (" + r.def.defName + ") can't be written the short way; written like this all the same. Please report this."); r.hash = r.def.shortHash; } } __result = r.hash; return false;
            }
        }
        // A map that is loaded: rock goes down all at once, before the other things. Tiles that something else stands on as well are left to the game
        public static long loaded; public static double loadMs;
        [HarmonyPatch(typeof(MapFileCompressor), nameof(MapFileCompressor.ThingsToSpawnAfterLoad))]
        static class Patch_Load
        {
            static bool Prepare() => On; static void Prefix(MapFileCompressor __instance) { if (!On) return; try { Load(__instance); } catch (Exception e) { Log.Error("[Gone to Plaid] Rock of a loaded map couldn't be put down at once: " + e); throw; } }
        }
        static readonly AccessTools.FieldRef<MapFileCompressor, Map> mapOf = AccessTools.FieldRefAccess<MapFileCompressor, Map>("map"); static readonly AccessTools.FieldRef<MapFileCompressor, byte[]> dataOf = AccessTools.FieldRefAccess<MapFileCompressor, byte[]>("compressedData"); static readonly AccessTools.FieldRef<Map, List<Thing>> thingsOf = AccessTools.FieldRefAccess<Map, List<Thing>>("loadedFullThings");
        static void Load(MapFileCompressor z)
        {
            var m = mapOf(z); var data = dataOf(z); int w = m.Size.x, h = m.Size.z, n = w * h; if (data == null || n < Big || data.Length != n * 2 || !(m.spawnedThings is ThingOwner<Thing>) || m.thingGrid == null || m.pathing == null || RocksFast.OthersThere(out _)) return; long t0 = Stopwatch.GetTimestamp();
            var hash = MemoryMarshal.Cast<byte, ushort>(data).ToArray(); var no = new byte[65536]; var kinds = new List<ThingDef>(); int major = ScribeMetaHeaderUtility.loadedGameVersionMajor, minor = ScribeMetaHeaderUtility.loadedGameVersionMinor; var seen = new bool[65536]; foreach (var v in hash) seen[v] = true;
            foreach (var d in DefDatabase<ThingDef>.AllDefsListForReading) if (d.shortHash != 0 && seen[d.shortHash] && kinds.Count < 250 && Can(d) && no[d.shortHash] == 0 && BackCompatibility.BackCompatibleThingDefWithShortHash_Force(d.shortHash, major, minor) == null) { kinds.Add(d); no[d.shortHash] = (byte)kinds.Count; } if (kinds.Count == 0) return;
            var other = new HashSet<int>(); if (thingsOf(m) is { } full) foreach (var t in full) if (t?.def != null) foreach (var c in t.OccupiedRect()) if (c.InBounds(m)) other.Add(c.z * w + c.x);
            var sheet = new byte[n]; WorkScheduler.For(n, 65536, (a, b) => { for (int i = a; i < b; i++) { byte k = no[hash[i]]; if (k == 0) continue; sheet[i] = k; hash[i] = 0; } }); foreach (int i in other) if (sheet[i] != 0) { hash[i] = kinds[sheet[i] - 1].shortHash; sheet[i] = 0; }
            var u = m.regionAndRoomUpdater; bool was = u.Enabled; u.Enabled = false; try { RocksFast.Loading = true; RocksFast.PutRows(m, 0, h, sheet, kinds); } finally { RocksFast.Loading = false; u.Enabled = was; } dataOf(z) = MemoryMarshal.AsBytes<ushort>(hash).ToArray(); foreach (byte k in sheet) if (k != 0) loaded++; loadMs += (Stopwatch.GetTimestamp() - t0) * 1e3 / Stopwatch.Frequency;
        }

        // ---------------------------------------------------------------- where it is, told each time it is looked up
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static List<Thing> Here(List<Thing> l, IntVec3 c) => l != null && l.GetType() == typeof(BuriedList) ? Told(Unsafe.As<BuriedList>(l), c) : l;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static List<Thing> Here(List<Thing> l, int i) => l != null && l.GetType() == typeof(BuriedList) ? Told(Unsafe.As<BuriedList>(l), At_(Unsafe.As<BuriedList>(l).rock, i)) : l;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Building Here(Building b, IntVec3 c) => b != null && b.GetType() == typeof(BuriedRock) ? Told(Unsafe.As<BuriedRock>(b), c) : b;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Building Here(Building b, int i) => b != null && b.GetType() == typeof(BuriedRock) ? Told(Unsafe.As<BuriedRock>(b), At_(Unsafe.As<BuriedRock>(b), i)) : b;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Thing Here(Thing b, IntVec3 c) => b != null && b.GetType() == typeof(BuriedRock) ? Told(Unsafe.As<BuriedRock>(b), c) : b;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Thing Here(Thing b, int i) => b != null && b.GetType() == typeof(BuriedRock) ? Told(Unsafe.As<BuriedRock>(b), At_(Unsafe.As<BuriedRock>(b), i)) : b;
        static IntVec3 At_(BuriedRock r, int i) => new IntVec3(i % r.of.w, 0, i / r.of.w);
        [MethodImpl(MethodImplOptions.NoInlining)] static Mineable Told(BuriedRock r, IntVec3 c) { if (Environment.CurrentManagedThreadId != owner) return r; if (careful > 0 && At(r.of, c.z * r.of.w + c.x) is { } t) return t; r.positionInt = c; return r; }
        [MethodImpl(MethodImplOptions.NoInlining)] static List<Thing> Told(BuriedList l, IntVec3 c) { var r = l.rock; if (Environment.CurrentManagedThreadId != owner) return l; if (careful > 0 && At(r.of, c.z * r.of.w + c.x) != null) return r.of.map.thingGrid.thingGrid[c.z * r.of.w + c.x]; r.positionInt = c; return l; }

        // ---------------------------------------------------------------- functions that take things from several tiles first and then do something to all of them
        // Inside of these whoever looks up a buried rock gets it as a thing of its own at once. Found by reading all functions of the game and of 230 mods that look at the things of a tile and take away or hurt some
        static int careful; public static bool Careful { set => careful += value ? 1 : -1; }
        static readonly string[] several =
        {
            "RimWorld.GenStep_SurveySite::Generate", "RimWorld.MechClusterUtility::SpawnCluster", "RimWorld.LandingOutcomeWorker_MinorGravshipCrash::ApplyOutcome", "RimWorld.BaseGen.SymbolResolver_WorkSite_Mining::Resolve", "RimWorld.RoadDefGenStep_Place::Place", "RimWorld.GravshipPlacementUtility::PlaceGravshipInMap", "RimWorld.GravshipUtility::GenerateGravship",
            "MAP_MechanoidMechanitor.GenStep_SunBossFacility::ClearRoomRoutes", "MAP_MechanoidMechanitor.JobDriver_HighEnergyLaserBeam::ApplyBuildingDamagePulse", "VehicleMapFramework.GravshipVehicleUtility::PlaceGravshipVehicle", "VehicleRaid.HoverCrashUtility::ClearImpactSite", "VanillaGravshipExpanded2.EnemyStructure::CaptureFrom", "VanillaGravshipExpanded2.GenStep_VacstoneMeteor::Generate", "VanillaGravshipExpanded.CompStructuralBeam::TriggerAdjacentCollapse",
            "Fortified.CompLaunchBackblast::Trigger", "Fortified.MapComponent_SeaPlatformSupport::Collapse", "Fortified.ShipSeparationUtility::ClearOrigin", "FieldTents.Building_FieldTent::PackContents", "FieldTents.Building_FieldTent::PrepareInterior", "DMS_Legion.CompAbilityEffect_WarStomp::OnJumpCompleted", "Exosuit.Verb_MeleeSweep::DoSweep", "AlphaArmoury.Projectile_FrostRay::Tick", "VanillaPsycastsExpanded.Projectile_FrostRay::Tick", "ELE_APB.Projectile_AP_B::DoDamage", "Vehicles.VehiclePawn::TryDamageObstructions", "Milira.CompAbilityEffect_Sickle::Apply",
        };
        public static int CarefulIn; [HarmonyPatch]
        static class Patch_Several
        {
            static List<MethodBase> found; static bool Prepare() { if (!On) return false; if (found == null) { found = new List<MethodBase>(); var names = new HashSet<string>(); foreach (var s in several.Concat(ModCompat.Careful())) { int k = s.IndexOf("::"); var t = AccessTools.TypeByName(s.Substring(0, k)); if (t == null || !names.Add(s)) continue; foreach (var m in AccessTools.GetDeclaredMethods(t)) if (m.Name == s.Substring(k + 2) && !m.IsAbstract && !m.IsGenericMethodDefinition) found.Add(m); } // (each thing around a place once: rocks of a kind would count as one)
                foreach (var m in AccessTools.GetDeclaredMethods(typeof(GenRadial))) if (m.Name == nameof(GenRadial.RadialDistinctThingsAround)) try { if (AccessTools.EnumeratorMoveNext(m) is { } n) found.Add(n); } catch { } CarefulIn = found.Count; } return found.Count > 0; }
            static IEnumerable<MethodBase> TargetMethods() => found; [HarmonyPriority(Priority.First)] static void Prefix() => careful++; static void Finalizer() => careful--;
        }

        [HarmonyPatch]
        static class Patch_Look
        {
            static bool Prepare() => On;
            static IEnumerable<MethodBase> TargetMethods()
            {
                var one = new[] { typeof(IntVec3) }; var two = new[] { typeof(int) }; yield return AccessTools.Method(typeof(ThingGrid), nameof(ThingGrid.ThingsListAt), one); yield return AccessTools.Method(typeof(ThingGrid), nameof(ThingGrid.ThingsListAtFast), one); yield return AccessTools.Method(typeof(ThingGrid), nameof(ThingGrid.ThingsListAtFast), two);
                yield return AccessTools.Method(typeof(ThingGrid), nameof(ThingGrid.ThingAt), new[] { typeof(IntVec3), typeof(ThingCategory) }); yield return AccessTools.Method(typeof(ThingGrid), nameof(ThingGrid.ThingAt), new[] { typeof(IntVec3), typeof(ThingDef) });
                yield return AccessTools.Method(typeof(EdificeGrid), "get_Item", one); yield return AccessTools.Method(typeof(EdificeGrid), "get_Item", two); yield return AccessTools.Method(typeof(CoverGrid), "get_Item", one); yield return AccessTools.Method(typeof(CoverGrid), "get_Item", two);
            }
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code, MethodBase __originalMethod)
            {
                var back = ((MethodInfo)__originalMethod).ReturnType; var by = __originalMethod.GetParameters()[0].ParameterType; var here = AccessTools.Method(typeof(Buried), nameof(Here), new[] { back, by });
                foreach (var c in code) { if (c.opcode == OpCodes.Ret) { yield return new CodeInstruction(OpCodes.Ldarg_1) { labels = c.labels, blocks = c.blocks }; yield return new CodeInstruction(OpCodes.Call, here); yield return new CodeInstruction(OpCodes.Ret); } else yield return c; }
            }
        }
        // (the one that gives the things of a tile one after the other reads the list itself)
        [HarmonyPatch(typeof(ThingGrid), nameof(ThingGrid.ThingsAt))]
        static class Patch_Each { static bool Prepare() => On; static void Prefix(ThingGrid __instance, IntVec3 __0) { if (any && __0.InBounds(__instance.map)) Here(__instance.thingGrid[__instance.map.cellIndices.CellToIndex(__0)], __0); } }

        // ---------------------------------------------------------------- when it has to be a thing of its own
        [HarmonyPatch(typeof(ThingGrid), "RegisterInCell")]
        static class Patch_Put { static bool Prepare() => On; [HarmonyPriority(Priority.First)] static void Prefix(ThingGrid __instance, IntVec3 __1) { if (any) Open(__instance.map, __1); } }
        [HarmonyPatch(typeof(EdificeGrid), nameof(EdificeGrid.DeRegister))]
        static class Patch_Gone { static bool Prepare() => On; static void Postfix(EdificeGrid __instance, Building __0) { if (any && __0?.def?.building != null && __0.def.building.isNaturalRock) Around(__instance.map, __0.OccupiedRect()); } }
        [HarmonyPatch(typeof(Mineable), nameof(Mineable.DestroyMined))]
        static class Patch_Mined { static bool Prepare() => On; [HarmonyPriority(Priority.First)] static bool Prefix(Mineable __instance, Pawn __0) { if (!(__instance is BuriedRock r)) return true; Own(r)?.DestroyMined(__0); return false; } }
        // (these look at the things of a tile and keep note of those they have dealt with)
        [HarmonyPatch(typeof(Explosion), "AffectCell")]
        static class Patch_Blast { static bool Prepare() => On; [HarmonyPriority(Priority.First)] static void Prefix(Explosion __instance, IntVec3 __0) { if (any) Open(__instance.Map, __0); } }
        [HarmonyPatch(typeof(RoofCollapserImmediate), "DropRoofInCellPhaseOne")]
        static class Patch_Falls { static bool Prepare() => On; [HarmonyPriority(Priority.First)] static void Prefix(IntVec3 __0, Map __1) { if (any) Open(__1, __0); } }
        [HarmonyPatch(typeof(Selector), nameof(Selector.Select))]
        static class Patch_Pick { static bool Prepare() => On; [HarmonyPriority(Priority.First)] static void Prefix(ref object __0) { if (__0 is BuriedRock r) __0 = Own(r) ?? __0; } }
        // the maps get other numbers when one of them goes
        [HarmonyPatch(typeof(Game), nameof(Game.DeinitAndRemoveMap))]
        static class Patch_Maps { static bool Prepare() => On; static void Postfix() { if (!any) return; foreach (var m in Find.Maps) if (For(m) is { } o) foreach (var r in o.rocks.Values) r.mapIndexOrState = (sbyte)m.Index; } }
        [HarmonyPatch(typeof(MapGenerator), nameof(MapGenerator.GenerateMap))]
        static class Patch_Maker { static bool Prepare() => On; [HarmonyPriority(Priority.First)] static void Prefix(out int __state) { __state = owner; owner = Environment.CurrentManagedThreadId; } static void Finalizer(int __state) => owner = __state; }

        // (this mod is switched off while a big map is there)
        internal static void GiveBack() { if (!any) return; foreach (var m in Verse.Find.Maps ?? new List<Map>()) OpenAll(m); }

        public static string Report() => buried + loaded == 0 ? "" : $"{buried:N0} buried ({buryMs:N0} ms), {owned:N0} of them made things of their own, asked twice {twice:N0}";
    }
}
