using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.Profile;

namespace GoneToPlaid
{
    // ------------------------------------------------------------------------------------------------------------
    // Some of this mod's remembered answers held on to pawns, regions or a map: the "no bed for this patient" memory
    // and the wall-only reachability pieces. After leaving a game (or loading another) the old game stayed in memory
    // until those were next refreshed, which could be never in a session that only loads saves. Here they are let go
    // whenever a game is started, loaded or left, or a map is removed.
    [HarmonyPatch]
    public static class ForgetOldGames
    {
        public static int times;
        static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(Game), nameof(Game.ClearCaches));
            yield return AccessTools.Method(typeof(MemoryUtility), nameof(MemoryUtility.ClearAllMapsAndWorld));
            yield return AccessTools.Method(typeof(MapDeiniter), nameof(MapDeiniter.Deinit));
        }
        static void Postfix() => ForgetAll();

        public static void ForgetAll()
        {
            times++;
            try { ReachPieces.Forget(); } catch { }
            try { ModPlay.Forget(); } catch { }
            try { ModCompat.Forget(); } catch { }
            try { QuickPeople.Forget(); } catch { }
            try { RescueBedMemory.Forget(); } catch { }
            try { PathSearch.Tidy(); } catch { }
            try { WorldObjectsKeepCopy.Forget(); } catch { }
            try { MapGenBulkDespawn.Forget(); } catch { }
            try { ReservationIndex.Forget(); } catch { }
            try { MapChanges.Forget(); OpenRoofNumbers.Forget(); FireMarks.Forget(); IngredientKinds.Forget(); } catch { }
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // The long lists grown ahead during map generation (see MapGenPresize) are given back their spare room once the
    // map is made, keeping an eighth to grow into. Only the lists' capacity changes; contents and order are untouched.
    [HarmonyPatch(typeof(MapGenerator), nameof(MapGenerator.GenerateMap))]
    public static class TrimAfterMapGen
    {
        public static long freedBytes; public static int trimmed;
        static readonly AccessTools.FieldRef<ListerThings, Dictionary<ThingDef, List<Thing>>> listsByDef = AccessTools.FieldRefAccess<ListerThings, Dictionary<ThingDef, List<Thing>>>("listsByDef");
        static readonly AccessTools.FieldRef<ListerThings, List<Thing>[]> listsByGroup = AccessTools.FieldRefAccess<ListerThings, List<Thing>[]>("listsByGroup");
        static bool Prepare() => PlaidMod.Settings.speedPresize;

        static void Postfix(Map __result)
        {
            try { StatCacheFixes.EmptyBig("a map was made"); } catch { }
            if (__result?.listerThings == null || MapGenPresize.grown == 0) return;
            try
            {
                var l = __result.listerThings;
                foreach (var kv in listsByDef(l)) Trim(kv.Value);
                var g = listsByGroup(l);
                if (g != null) foreach (var x in g) Trim(x);
            }
            catch { }
        }

        static void Trim(List<Thing> l)
        {
            if (l == null || l.Capacity < 65536) return;
            int want = l.Count + Math.Max(1024, l.Count / 8);
            if (l.Capacity <= want + want / 4) return;
            freedBytes += (l.Capacity - want) * (long)IntPtr.Size;
            l.Capacity = want;
            trimmed++;
        }
    }
}

namespace GoneToPlaid.Benchmark
{
    // What the heap holds, without the gaps the garbage collector leaves in it, plus this mod's own big structures.
    public static class MemoryReport
    {
        // live memory after a full, compacting collection (large objects compacted too), without free gaps
        public static (long liveMb, long heapMb, long gapsMb) Live()
        {
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, true, true);
            var info = GC.GetGCMemoryInfo(GCKind.FullBlocking);
            long heap = info.HeapSizeBytes, gaps = info.FragmentedBytes;
            return ((heap - gaps) >> 20, heap >> 20, gaps >> 20);
        }

        public static string Mine()
        {
            var (lists, entries, bytes) = ListIndex.Memory();
            return $"list index {lists} lists, {entries:N0} entries, {bytes >> 20:N0} MB; spare list room given back after map generation {TrimAfterMapGen.freedBytes >> 20:N0} MB ({TrimAfterMapGen.trimmed} lists); old games let go {ForgetOldGames.times}";
        }
    }
}
