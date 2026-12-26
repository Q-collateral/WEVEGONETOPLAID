// The part of ModCompat about making maps, where another mod does more than hang on to a function.
//
//  - Map Preview draws a small picture of a place before the player settles there. For that it runs some of the game's steps (height, ground, rivers, lakes) on a thread of its own, for a map that is only half there.
//    This mod keeps out of that thread altogether: its tables are for the one map that is really being made. While it draws, Map Preview changes some thirty functions of the game (and takes that back later). Those changes do nothing anywhere else, so they don't count as changes.
//  - Geological Landforms makes the shape of the land. Its roofs, its amount of ore and its rules for hives in caves are asked for in the same places as in the game's own steps. Its biomes for single tiles are asked by its own answer to "which biome is here?".
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Verse;

namespace GoneToPlaid
{
    public static partial class ModCompat
    {
        static (string change, For where, string why)[] OfMaps() => new (string, For, string)[]
        {
            ("GeologicalLandforms.Patches.Patch_RimWorld_MapGenUtility::BiomeAt_Prefix", For.Growing, "Geological Landforms: the biome of a tile where several meet; it is asked"),
            ("GeologicalLandforms.Patches.Patch_RimWorld_MapGenUtility::IsMixedBiome_Prefix", For.Growing, "Geological Landforms: whether several biomes meet here; it is asked"),
            ("GeologicalLandforms.Patches.Patch_RimWorld_GenStep_RocksFromGrid::Generate_Transpiler", For.Rocks, "Geological Landforms: roofs and amount of ore of a landform; asked in the same places"),
            ("GeologicalLandforms.Patches.Patch_RimWorld_GenStep_CaveHives::Generate_Transpiler", For.Hives, "Geological Landforms: how many hives, and none in water; asked in the same places"),
            ("GeologicalLandforms.Patches.Patch_RimWorld_GenStep_Scatterer::Generate_Prefix", For.Rocks, "Geological Landforms: how near to the edge something may be; set before this mod looks"),
            ("GeologicalLandforms.Patches.Patch_RimWorld_GenStep_Scatterer::Generate_Postfix", For.Rocks, "Geological Landforms: puts that back"),
        };

        // ================================================================ Map Preview
        // its changes that only do something while it draws
        internal static bool OnlyPreviews(Patch p) => p.PatchMethod?.DeclaringType?.FullName is { } n && n.StartsWith("MapPreview.", StringComparison.Ordinal) && Previews;
        static bool previewsSeen, previews; static Func<bool> drawing;
        static bool Previews
        {
            get
            {
                if (previewsSeen) return previews; lock (gate)
                {
                    if (previewsSeen) return previews; try { var t = AccessTools.TypeByName("MapPreview.MapPreviewGenerator"); if (t != null) { drawing = AccessTools.MethodDelegate<Func<bool>>(Must(AccessTools.PropertyGetter(t, "IsGeneratingOnCurrentThread"), "IsGeneratingOnCurrentThread")); previews = true; } } catch (Exception e) { previews = false; Say("Map Preview: " + e.Message); }
                    previewsSeen = true; return previews;
                }
            }
        }
        // is this the thread on which a preview is drawn, right now?
        internal static bool Preview => Previews && Environment.CurrentManagedThreadId != SpeedCaches.mainThread && drawing();

        // ================================================================ Geological Landforms
        static bool landsSeen, lands; static Action<Map> landRoofs; static Func<FloatRange, Map, FloatRange> landOre; static Func<float> landHives; static Action<Map, List<IntVec3>> landDry;
        internal static bool Lands
        {
            get
            {
                if (landsSeen) return lands; lock (gate)
                {
                    if (landsSeen) return lands; try
                    {
                        var r = AccessTools.TypeByName("GeologicalLandforms.Patches.Patch_RimWorld_GenStep_RocksFromGrid"); if (r != null)
                        {
                            var h = Must(AccessTools.TypeByName("GeologicalLandforms.Patches.Patch_RimWorld_GenStep_CaveHives"), "hives"); landRoofs = AccessTools.MethodDelegate<Action<Map>>(M(r, "SetRoofsFromLandform")); landOre = AccessTools.MethodDelegate<Func<FloatRange, Map, FloatRange>>(M(r, "AdjustMineables"));
                            landHives = AccessTools.MethodDelegate<Func<float>>(M(h, "CaveCellsPerHive")); landDry = AccessTools.MethodDelegate<Action<Map, List<IntVec3>>>(M(h, "RemoveWaterCells")); lands = true;
                        }
                    }
                    catch (Exception e) { lands = false; Say("Geological Landforms: " + e.Message); }
                    landsSeen = true; return lands;
                }
            }
        }
        // (nothing without that mod)
        internal static void LandRoofs(Map m) { if (Lands) landRoofs(m); }
        internal static FloatRange LandOre(FloatRange f, Map m) => Lands ? landOre(f, m) : f;
        internal static float CavesPerHive => Lands ? landHives() : 1000f;
        internal static void LandDry(Map m, List<IntVec3> l) { if (Lands) landDry(m, l); }
    }
}
