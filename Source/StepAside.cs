// Other mods that change how the map is drawn (levels on top of each other, tents, vehicles that are maps) read or draw squares this mod wouldn't have made yet, or whose lists it has let
// go of. Wherever another mod has changed one of these pieces of the game, the matching parts of this mod stay out for as long as that mod is loaded. Looked at once, at the main menu.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Verse;

namespace GoneToPlaid
{
    public static class StepAside
    {
        public static string Told = "";
        static readonly (string type, string[] methods, long parts)[] watched =
        {
            ("Verse.MapDrawer", new[] { "DrawMapMesh", "MapMeshDrawerUpdate_First", "WholeMapChanged", "MapMeshDirty", "get_ViewRect", "GetSunShadowsViewRect" }, MapWork.Pieces | MapWork.PieceMemory | MapWork.Blocks | MapWork.Squares),
            ("Verse.Section", new[] { "RegenerateAllLayers", "RegenerateDirtyLayers", "RegenerateSingleLayer", "TryUpdate", "DrawSection", "DrawDynamicSections" }, MapWork.Pieces | MapWork.PieceMemory | MapWork.Blocks | MapWork.Squares),
            ("Verse.MapDrawLayer", new[] { "DrawLayer", "FinalizeMesh", "GetSubMesh", "RefreshSubMeshBounds" }, MapWork.PieceMemory | MapWork.Blocks), ("Verse.SectionLayer", new[] { "DrawLayer", "Regenerate" }, MapWork.PieceMemory | MapWork.Blocks), ("Verse.LayerSubMesh", new[] { "FinalizeMesh", "Clear" }, MapWork.PieceMemory | MapWork.Blocks),
            ("Verse.DynamicDrawManager", new[] { "DrawDynamicThings", "ComputeCulledThings", "PreDrawVisibleThings" }, MapWork.Turning | MapWork.Places),
            ("Verse.CameraDriver", new[] { "get_CurrentViewRect" }, MapWork.Pieces | MapWork.Blocks | MapWork.Turning),
        };
        internal static void Look()
        {
            long aside = 0; var why = new Dictionary<string, HashSet<string>>(); foreach (var (tn, ms, parts) in watched)
            {
                var t = Named.Type(tn); if (t == null) continue; foreach (var n in ms) foreach (var m in t.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly).Where(m => m.Name == n && !m.IsAbstract))
                    foreach (var o in Optimizations.OtherOwners(m)) { if (o.StartsWith("wevegone.")) continue; aside |= parts; if (!why.TryGetValue(o, out var l)) why[o] = l = new HashSet<string>(); l.Add(t.Name + "." + n); }
            }
            MapWork.Aside = aside; MapWork.Parts = MapWork.Usual; Told = aside == 0 ? "" : $"{Benchmark.PartsCompare.Names(aside)}: the game's own way, because of {string.Join("; ", why.Select(x => $"{x.Key} ({string.Join(", ", x.Value.Take(4))})"))}"; if (aside != 0) Log.Message("[Gone to Plaid] Stepping aside for other mods' drawing: " + Told);
        }
    }
}
