// Other mods that change how the map is drawn (levels on top of each other, tents, vehicles that are maps) read or draw squares this mod wouldn't have made yet, or whose lists it has let
// go of. Wherever another mod has changed one of these pieces of the game in a way
// this mod doesn't know (ModCompat), the matching parts of this mod stay out for as long as that mod is loaded. Looked at once, at the main menu.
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
        // who keeps the map on demand out; with As above, So below II alone it works in a quieter way (MapPieces.Quiet)
        public static readonly HashSet<string> OnPieces = new HashSet<string>(); public const string Floors = "astryl.asabovesobelow"; public static bool OnlyFloors => OnPieces.Count == 1 && OnPieces.Contains(Floors);
        static readonly (string type, string[] methods, long parts, ModCompat.For what)[] watched =
        {
            ("Verse.MapDrawer", new[] { "DrawMapMesh", "MapMeshDrawerUpdate_First", "WholeMapChanged", "MapMeshDirty", "get_ViewRect", "GetSunShadowsViewRect" }, MapWork.Pieces | MapWork.PieceMemory | MapWork.Blocks | MapWork.Squares, ModCompat.For.Drawing),
            ("Verse.Section", new[] { "RegenerateAllLayers", "RegenerateDirtyLayers", "RegenerateSingleLayer", "TryUpdate", "DrawSection", "DrawDynamicSections" }, MapWork.Pieces | MapWork.PieceMemory | MapWork.Blocks | MapWork.Squares, ModCompat.For.Drawing),
            ("Verse.MapDrawLayer", new[] { "DrawLayer", "FinalizeMesh", "GetSubMesh", "RefreshSubMeshBounds" }, MapWork.PieceMemory | MapWork.Blocks, ModCompat.For.Drawing), ("Verse.SectionLayer", new[] { "DrawLayer", "Regenerate" }, MapWork.PieceMemory | MapWork.Blocks, ModCompat.For.Drawing), ("Verse.LayerSubMesh", new[] { "FinalizeMesh", "Clear" }, MapWork.PieceMemory | MapWork.Blocks, ModCompat.For.Drawing),
            ("Verse.DynamicDrawManager", new[] { "DrawDynamicThings", "ComputeCulledThings", "PreDrawVisibleThings" }, MapWork.Turning | MapWork.Places, ModCompat.For.Moving),
            ("Verse.CameraDriver", new[] { "get_CurrentViewRect" }, MapWork.Pieces | MapWork.Blocks | MapWork.Turning, ModCompat.For.Moving),
        };
        internal static void Look()
        {
            long aside = 0; OnPieces.Clear(); var why = new Dictionary<string, HashSet<string>>(); foreach (var (tn, ms, parts, what) in watched)
            {
                var t = Named.Type(tn); if (t == null) continue; foreach (var n in ms) foreach (var m in t.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly).Where(m => m.Name == n && !m.IsAbstract))
                    foreach (var o in ModCompat.Unknown(m, what)) { aside |= parts; if ((parts & MapWork.Pieces) != 0) OnPieces.Add(o); if (!why.TryGetValue(o, out var l)) why[o] = l = new HashSet<string>(); l.Add(t.Name + "." + n); }
            }
            MapWork.Aside = aside; MapWork.Parts = MapWork.Usual; Told = aside == 0 ? "" : $"{Benchmark.PartsCompare.Names(aside)}: the game's own way, because of {string.Join("; ", why.Select(x => $"{x.Key} ({string.Join(", ", x.Value.Take(4))})"))}"; if (MapPieces.Quiet) Told += ". On maps with more than " + MapPieces.QuietFrom + " squares the map is still made on demand"; if (aside != 0) Log.Message("[Gone to Plaid] Stepping aside for other mods' drawing: " + Told);
        }
    }
}
