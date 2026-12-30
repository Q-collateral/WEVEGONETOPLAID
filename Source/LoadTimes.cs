using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace GoneToPlaid
{
    // How long the parts of loading a save take: one line for each load in MapTimes.txt. The clocks are put in when the first save is loaded, so a start without one costs nothing.
    public static class LoadTimes
    {
        static readonly Dictionary<MethodBase, string> names = new Dictionary<MethodBase, string>(); static bool put;
        static void PutIn()
        {
            if (put) return; put = true; var h = new Harmony("wevegone.toplaid.loadtimes"); var pre = new HarmonyMethod(typeof(LoadTimes), nameof(Before)) { priority = Priority.First }; var post = new HarmonyMethod(typeof(LoadTimes), nameof(After)) { priority = Priority.Last };
            void Clock(Type t, string method, string name, params Type[] args) { try { var m = t == null ? null : args.Length > 0 ? AccessTools.DeclaredMethod(t, method, args) : AccessTools.GetDeclaredMethods(t).FirstOrDefault(x => x.Name == method); if (m == null || names.ContainsKey(m)) return; names[m] = name; h.Patch(m, prefix: pre, finalizer: post); } catch (Exception e) { Log.Message("[Gone to Plaid] No clock for " + name + ": " + (e.InnerException ?? e).Message); } }
            Clock(typeof(ScribeLoader), nameof(ScribeLoader.InitLoading), "reading the file"); Clock(typeof(Game), "ExposeSmallComponents", "the game's own parts"); Clock(typeof(World), nameof(World.ExposeData), "the planet"); Clock(typeof(Map), nameof(Map.ExposeData), "the map's grids and other mods' parts of it");
            Clock(typeof(CrossRefHandler), nameof(CrossRefHandler.ResolveAllCrossReferences), "links"); Clock(typeof(PostLoadIniter), nameof(PostLoadIniter.DoAllPostLoadInits), "after reading"); Clock(typeof(Map), nameof(Map.FinalizeLoading), "putting the things down"); Clock(typeof(Map), nameof(Map.FinalizeInit), "finishing the map");
            Clock(typeof(RegionAndRoomUpdater), nameof(RegionAndRoomUpdater.RebuildAllRegionsAndRooms), "areas and rooms"); Clock(typeof(WealthWatcher), nameof(WealthWatcher.ForceRecount), "wealth"); Clock(typeof(WaterBodyTracker), nameof(WaterBodyTracker.ConstructBodies), "water"); Clock(typeof(TemperatureVacuumSaveLoad), "ApplyLoadedDataToRegions", "temperatures");
            Clock(typeof(MapComponentUtility), nameof(MapComponentUtility.FinalizeInit), "other mods' parts of the map, together"); Clock(typeof(Game), nameof(Game.FinalizeInit), "finishing the game"); Clock(AccessTools.TypeByName("AsAboveSoBelow.ABSkySync"), "FlushDeferred", "the floors above follow");
        }
        static void Before(out (int, long) __state) => __state = MapTimes.Mark();
        static void After(MethodBase __originalMethod, (int, long) __state) { if (names.TryGetValue(__originalMethod, out var n)) MapTimes.Since(n, __state); }

        [HarmonyPatch(typeof(SavedGameLoaderNow), nameof(SavedGameLoaderNow.LoadGameFromSaveFileNow))]
        static class Patch_Load
        {
            [HarmonyPriority(Priority.First)] static void Prefix(string __0) { try { PutIn(); MapTimes.LoadBegins(__0); } catch (Exception e) { Log.Warning("[Gone to Plaid] Times of loading: " + e.Message); } }
            [HarmonyPriority(Priority.Last)] static void Finalizer(Exception __exception) { try { MapTimes.LoadEnds(__exception == null); } catch (Exception e) { Log.Warning("[Gone to Plaid] Times of loading: " + e.Message); } }
        }
    }
}
