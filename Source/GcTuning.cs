using System;
using System.Runtime;
using HarmonyLib;
using RimWorld;
using Verse;

namespace GoneToPlaid
{
    // Garbage collector settings a mod can change while the game runs. Both are off by default and are meant to be
    // measured with the benchmark first:
    //  - Map generation: the 1000x1000 benchmark map spent ~3 s of its 26 s in ~94 collections. With "no collections
    //    while a map is made", the runtime is asked to set aside the given amount of memory and not collect until it
    //    is used up (GC.TryStartNoGCRegion). Memory use goes up by up to that amount while the map is made.
    //  - Play: "sustained low latency" asks the collector to avoid full blocking collections while playing.
    // Neither changes anything in the game itself.
    public static class GcTuning
    {
        public static string lastMapGen = "not used";
        static bool inRegion;
        static GCLatencyMode? savedMode;

        public static string Describe()
        {
            try
            {
                var info = GC.GetGCMemoryInfo();
                return (GCSettings.IsServerGC ? "server" : "workstation") + " GC, " + GCSettings.LatencyMode + ", "
                    + (System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported ? "" : "no dynamic code, ")
                    + "memory limit " + (info.TotalAvailableMemoryBytes >> 20).ToString("N0") + " MB";
            }
            catch { return "?"; }
        }

        // A no-collection window: the runtime sets the memory aside up front and doesn't collect until it is used up.
        // The size asked for is capped at a fifth of the memory the machine has; if the runtime refuses that size,
        // half is asked for, down to 256 MB.
        static string Window(int mb, int largeMb, out bool started)
        {
            started = false;
            if (mb <= 0) return "not used"; PlayWindow.End();
            if (GCSettings.LatencyMode == GCLatencyMode.NoGCRegion) return "a window was already open";
            long avail = 0; try { avail = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes; } catch { }
            long want = (long)mb << 20;
            if (avail > 0) want = Math.Min(want, avail / 5);
            string why = "";
            for (long b = want; b >= (256L << 20); b /= 2)
            {
                try
                {
                    // (told how much of it is for large objects, the runtime sets that much aside; not told, it sets the whole size aside twice)
                    long large = largeMb <= 0 ? 0 : Math.Min((long)largeMb << 20, b); if (large > 0 ? GC.TryStartNoGCRegion(b + large, large, true) : GC.TryStartNoGCRegion(b, true)) { started = true; windowMb = b >> 20; return "no collections for the first " + (b >> 20).ToString("N0") + " MB" + (b < ((long)mb << 20) ? " (asked " + mb.ToString("N0") + ")" : ""); }
                    why = "refused";
                }
                catch (ArgumentOutOfRangeException) { why = "too big"; }
                catch (Exception e) { return "the runtime refused: " + e.Message; }
            }
            return "the runtime refused every size (" + why + ")";
        }
        static string Close()
        {
            try
            {
                if (GCSettings.LatencyMode == GCLatencyMode.NoGCRegion) { GC.EndNoGCRegion(); return ", ended normally"; }
                return ", used up before the end";
            }
            catch (Exception e) { return ", " + e.Message; }
        }
        public static long windowMb; public static bool Busy => inMapGen || inLoad;
        static bool inMapGen, inLoad;
        static readonly System.Diagnostics.Stopwatch loadClock = new System.Diagnostics.Stopwatch();
        public static string lastLoad = "not used";
        // for the benchmark: a size used instead of the setting (-1: the setting)
        public static int loadMbOverride = -1;
        public static bool loadCleanup;

        [HarmonyPatch(typeof(MapGenerator), nameof(MapGenerator.GenerateMap))]
        static class Patch_MapGen
        {
            [HarmonyPriority(Priority.First)]
            static void Prefix(IntVec3 __0)
            {
                var s = PlaidMod.Settings; lastMapGen = "not used"; if (s == null || inMapGen || inLoad) return; int mb = mapMbOverride >= 0 ? mapMbOverride : s.gcNoCollectMapGenMb; bool own = false; if (mb == 0 && mapMbOverride < 0 && LoadWork.Has(LoadWork.Memory) && !Making.Off) { mb = ForMap(__0); own = true; }
                if (mb <= 0) return; var w = System.Diagnostics.Stopwatch.StartNew(); lastMapGen = Window(mb, Math.Max(128, mb * 3 / 10), out inMapGen) + (own ? "" : " (chosen)") + $", set aside in {w.Elapsed.TotalMilliseconds:0} ms";
            }
            [HarmonyPriority(Priority.Last)]
            static Exception Finalizer(Exception __exception)
            {
                if (inMapGen) { inMapGen = false; lastMapGen += Close(); }
                return __exception;
            }
        }

        // For a new map when nothing was chosen: about 1,000 bytes a tile is what stays of it in the end; at most 8 GB and at most a third of the memory that is free.
        public static int mapMbOverride = -1;
        static int ForMap(IntVec3 size)
        {
            try { long tiles = (long)size.x * size.z; if (tiles < 4000000) return 0;   // (1000 x 1000: no faster, 1 GB more)
                var info = GC.GetGCMemoryInfo(); long free = (info.TotalAvailableMemoryBytes - info.MemoryLoadBytes) >> 20; long mb = Math.Min(Math.Min(256 + tiles * 1000 / 1048576, 8192), free / 3); return mb < 512 ? 0 : (int)mb; } catch { return 0; }
        }

        // How much to set aside for a save when nothing was chosen: by the size of the file, at most 6 GB and at most a third of the memory that is free.
        static int ForSave(string name)
        {
            try
            {
                var f = new System.IO.FileInfo(GenFilePaths.FilePathForSavedGame(name)); if (!f.Exists || f.Length < 20L << 20) return 0; var info = GC.GetGCMemoryInfo(); long free = (info.TotalAvailableMemoryBytes - info.MemoryLoadBytes) >> 20;
                long mb = Math.Min(Math.Min(512 + (f.Length >> 20) * 30, 6144), free / 3); return mb < 512 ? 0 : (int)mb;
            }
            catch { return 0; }
        }

        // Loading a save: the file is read and the game built on a loading thread, then the map's sections are drawn
        // on the main thread. A 16 s load of the benchmark save spent about 6 s of it in 370 collections. The window
        // opens when loading starts and closes on the first frame after loading is over.
        [HarmonyPatch(typeof(SavedGameLoaderNow), nameof(SavedGameLoaderNow.LoadGameFromSaveFileNow))]
        static class Patch_Load
        {
            [HarmonyPriority(Priority.First)]
            static void Prefix(string __0)
            {
                var s = PlaidMod.Settings;
                int mb = loadMbOverride >= 0 ? loadMbOverride : (s?.gcNoCollectLoadMb ?? 0); if (mb == 0 && loadMbOverride < 0 && LoadWork.Has(LoadWork.Memory)) mb = ForSave(__0);
                if (mb <= 0 || inLoad || inMapGen) { if (mb <= 0) lastLoad = "not used"; return; }
                lastLoad = Window(mb, loadMbOverride >= 0 ? 0 : Math.Max(256, mb * 3 / 10), out inLoad);
                if (inLoad) loadClock.Restart();
            }
        }
        [HarmonyPatch(typeof(Root), nameof(Root.Update))]
        static class Patch_LoadOver
        {
            static void Postfix()
            {
                if (!inLoad || LongEventHandler.AnyEventNowOrWaiting) return;
                inLoad = false; LeakFixes.LoaderRoom();
                lastLoad += Close() + $" after {loadClock.Elapsed.TotalSeconds:0.0} s";
                if (loadCleanup)
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, true, true);
                    lastLoad += $", full collection after it {sw.Elapsed.TotalMilliseconds:N0} ms";
                }
            }
        }

        // play: applied when a game is running, put back at the main menu
        [HarmonyPatch(typeof(Game), nameof(Game.UpdatePlay))]
        static class Patch_Play
        {
            static void Postfix()
            {
                var s = PlaidMod.Settings;
                if (s == null || !s.gcSustainedLowLatency) { Restore(); return; }
                if (GCSettings.LatencyMode == GCLatencyMode.NoGCRegion) return;
                if (GCSettings.LatencyMode != GCLatencyMode.SustainedLowLatency)
                {
                    savedMode ??= GCSettings.LatencyMode;
                    try { GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency; } catch { }
                }
            }
        }

        public static void Restore()
        {
            if (savedMode == null) return;
            try { if (GCSettings.LatencyMode == GCLatencyMode.SustainedLowLatency) GCSettings.LatencyMode = savedMode.Value; } catch { }
            savedMode = null;
        }
    }
}
