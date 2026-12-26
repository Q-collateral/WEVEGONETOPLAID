using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace GoneToPlaid
{
    // Once a piece of the game's code has run for a while, .NET builds short functions right into the ones that call them. A patch put on such a
    // function afterwards is never reached from there (tested: 0 of 1,000 calls), and a part of this mod that has to hear about every change would
    // miss some. Harmony marks a function it patches as "never build in", but only from then on. So the functions which parts of the mod patch later
    // (when a map is made, or in the benchmark after a run of the base game) are marked right when the game starts.
    public static class KeptApart
    {
        public static int marked; public static string Problem = "";
        static object triple; static MethodInfo mark;
        static bool Find()
        {
            if (mark != null) return true; if (Problem != "") return false;
            try { var t = typeof(Harmony).Assembly.GetType("MonoMod.Core.Platforms.PlatformTriple") ?? AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("MonoMod.Core.Platforms.PlatformTriple")).FirstOrDefault(x => x != null); triple = AccessTools.PropertyGetter(t, "Current").Invoke(null, null); mark = AccessTools.Method(t, "TryDisableInlining"); if (mark == null) Problem = "not found"; }
            catch (Exception e) { Problem = (e.InnerException ?? e).Message; } return mark != null;
        }
        public static bool Mark(MethodBase m) { if (m == null || m.IsAbstract || !Find()) return false; try { var p = mark.GetParameters().Length == 1 ? new object[] { m } : new object[] { m, m.MethodHandle }; if (!(bool)mark.Invoke(triple, p)) return false; marked++; return true; } catch (Exception e) { Problem = (e.InnerException ?? e).Message; return false; } }
        static readonly (Type, string[])[] later =
        {
            (typeof(CompForbiddable), new[] { "set_Forbidden" }), (typeof(StatWorker), new[] { "ClearCacheForThing" }), (typeof(Area), new[] { "Set", "Invert", "Clear" }), (typeof(Thing), new[] { "SpawnSetup", "DeSpawn", "SetFaction", "SetFactionDirect" }), (typeof(ListerHaulables), new[] { "Check", "CheckAdd", "TryRemove" }),
            (typeof(RegionAndRoomUpdater), new[] { "RegenerateNewRegionsFromDirtyCells" }), (typeof(GenClosest), new[] { "ClosestThingReachable" }), (typeof(StoreUtility), new[] { "TryFindBestBetterStoreCellFor" }), (typeof(StorageSettings), new[] { "TryNotifyChanged" }), (typeof(HaulDestinationManager), new[] { "Notify_HaulDestinationChangedPriority" }),
            (typeof(SlotGroup), new[] { "Notify_AddedCell", "Notify_LostCell" }), (typeof(StorageGroupUtility), new[] { "SetStorageGroup" }), (typeof(RegionListersUpdater), new[] { "RegisterInRegions", "DeregisterInRegions" }), (typeof(ThingGrid), new[] { "Register", "Deregister" }), (typeof(ListerThings), new[] { "Add", "Remove" }), (typeof(Game), new[] { "DeinitAndRemoveMap" }),
            (typeof(PathGrid), new[] { "RecalcuateCellDirect", "RecalculatePerceivedPathCostAt" }), (typeof(RoofGrid), new[] { "SetRoof" }), (typeof(MapCellsInRandomOrder), new[] { "Get", "GetAll", "CreateListIfShould" }), (typeof(EdificeGrid), new[] { "Register", "DeRegister" }), (typeof(FogGrid), new[] { "Unfog", "Refog", "FloodUnfogAdjacent" }), (typeof(CompAssignableToPawn), new[] { "ForceAddPawn", "ForceRemovePawn", "SortAssignedPawns" }), (typeof(Room), new[] { "get_Owners" }), (typeof(PathFinderMapData), new[] { "Notify_CellDelta" }), (typeof(CompAttachBase), new[] { "AddAttachment", "RemoveAttachment" }), (typeof(FireUtility), new[] { "IsBurning", "ContainsStaticFire" }),
        };
        public static void Startup() { foreach (var (t, names) in later) foreach (var m in AccessTools.GetDeclaredMethods(t)) if (names.Contains(m.Name) && !m.IsGenericMethodDefinition) Mark(m); if (Problem != "") Log.Warning("[Gone to Plaid] short functions couldn't be kept apart: " + Problem); }
    }
}
