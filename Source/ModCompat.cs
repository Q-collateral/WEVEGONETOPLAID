// Everything this mod knows about other mods is in this file.
//
// The game's code is changed by many mods at once. Where another mod changes a piece of the game that this mod does faster, there are four ways to get along:
//  1. "It doesn't matter here." Most changes begin with a question ("is it a vehicle?", "is it a tent?") and do nothing for everything else. A change of that sort to "a thing is put on the map" has nothing to say
//     about wild plants or bare rock, so those can still be put down all at once. The table below lists these changes one by one, each with the places where it doesn't matter and why. All of them were read, none is guessed.
//  2. "They first." The other mod answers a question itself in a few cases ("no, this storage is full"). Then this mod's answer is asked for after theirs, and only if they had nothing to say.
//  3. "Theirs is done as well." Where their change does matter, it is done here too: by calling their own code, or by leaving the tiles and things it is about to the game.
//  4. "The game's way." Anything not listed here is unknown: then this mod keeps out of that piece, and the game does it with the other mod's change, only slower. That was the rule before, and it still is for every mod that isn't here.
//
// Looked at on 26 December 2026: 314 mods, 9,800 changes to the game, of which 170 are to the same functions as this mod's.
using System;
using System.Collections;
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
        // where a change of another mod is asked about
        [Flags]
        public enum For : uint
        {
            Anything = 0,               // (a piece this file has nothing to say about: every change of another mod counts)
            Plants = 1 << 0,            // all wild plants of a new map put down at once
            Rocks = 1 << 1,             // all rock and ore of a new map put down at once
            Growing = 1 << 2,           // which plants can grow where, asked once for each sort of ground
            Costs = 1 << 3,             // what walking costs on every tile, asked of the game by all cores
            Regions = 1 << 4,           // which things a part of the map lists, asked of the game by all cores
            Saving = 1 << 5,            // plants, dirt and rock written to a save and read from it
            Stock = 1 << 6,             // counting what lies in storage
            Ways = 1 << 7,              // the maps of walking costs that are kept from one search for a way to the next
            Reuse = 1 << 8,             // somebody away from the map used again
            Storage = 1 << 9,           // which storage near the goal may take something
            Accept = 1 << 10,           // does this storage take that thing?
            Beauty = 1 << 11,           // the beauty of the tiles around somebody
            Rooms = 1 << 12,            // areas put together to rooms
            Dirt = 1 << 13,             // pollution of a new map, all at once
            Weather = 1 << 14,          // what rain, snow and rot do to a tile
            Drawing = 1 << 15,          // the squares the map is drawn in
            Moving = 1 << 16,           // people and things that are drawn anew in each picture
            Cores = 1 << 17,            // ground, water and shadows of a square made by several cores
            Hives = 1 << 19,            // hives in caves
            Floors = 1 << 20,           // the floors above the ground of As above, So below II: ground and roofs of a whole floor put down at once
            Gone = 1 << 21,             // rock that is taken away to make room for another kind while a map is made
            Search = 1 << 23,           // the search for a way itself
            Way = 1 << 24,              // whether anything on the way is worth carrying along
            Ticks = 1 << 25,            // somebody's own tick: health and job
            Order = 1 << 22,            // the random order in which the tiles of a map are looked after
            Health = 1 << 26,           // how much a new thing can take: asked without a note for each (a map has millions of rocks)
            People = 1 << 18,           // the middle of a step while somebody is made (ModCompatPeople.cs)
        }

        const For Down = For.Plants | For.Rocks;

        // ================================================================ 1. changes that don't matter in these places
        static readonly (string change, For where, string why)[] known =
        {
            // ---------------- how much a new thing can take
            ("ELE_ArmorAssembly.Patch_AssemblySpeed::Prefix", For.Health, "Eerie Armor Assembly: only how fast people build"),
            ("ELE_ArmorAssembly.Patch_AssemblySpeed::Postfix", For.Health, "Eerie Armor Assembly: only how well people build"),
            ("VanillaSocialInteractionsExpanded.GetStatValue_Patch::Postfix", For.Health, "Vanilla Social Interactions Expanded: only how fast people research, learn and work"),
            ("VCE_Fishing.VCE_Fishing_JobDriver_Fish_MakeNewToils_Patch::Transpiler", For.Health, "Vanilla Fishing Expanded: only fishing"),
            // ---------------- As above, So below II: floors on top of each other in one map
            ("AsAboveSoBelow.Patch_GenStep_RocksFromGrid_ABScope::Prefix", For.Rocks, "As above, So below II: only notes that this step runs"),
            ("AsAboveSoBelow.Patch_GenStep_RocksFromGrid_ABScope::Postfix", For.Rocks, "As above, So below II: the same"),
            ("AsAboveSoBelow.Patch_GenSpawn_ABSkipDoomedRock::Prefix", Down, "As above, So below II: no rock on floors that are laid out later; done here for whole rows"),
            ("AsAboveSoBelow.Patch_GenSpawn_ABNoAirSpawn::Prefix", Down, "As above, So below II: nothing to stand on in the air; there are no floors yet, or it is that mod itself that builds them"),
            ("AsAboveSoBelow.Patch_GenSpawn_ABNoVoidSpawn::Prefix", Down, "As above, So below II: the same, for the strips between floors"),
            ("AsAboveSoBelow.Patch_GenSpawn_ABSkyfallerLanding::Prefix", Down, "As above, So below II: only for what falls from the sky"),
            ("AsAboveSoBelow.Patch_GenSpawn_ABLinkCancelsPlans::Transpiler", Down, "As above, So below II: only for stairs"),
            ("AsAboveSoBelow.ABPodDescent+ResolvePodSpawn::Prefix", Down, "As above, So below II: only for drop pods"),
            ("AsAboveSoBelow.Patch_Building_ABPlannedLandingFrameSpawn::Postfix", For.Rocks, "As above, So below II: only for planned stairs"),
            ("AsAboveSoBelow.Patch_RoofGrid_ABLandformSurfaceOnly::Prefix", For.Rocks, "As above, So below II: only while Geological Landforms lays its roofs, which goes through it here too"),
            ("AsAboveSoBelow.Patch_SetRoof_ABBandScope::Prefix", For.Rocks, "As above, So below II: a floor is worked on alone; asked here for whole rows"),
            ("AsAboveSoBelow.ABGravshipRoof::Postfix", For.Rocks, "As above, So below II: only on a gravship"),
            ("AsAboveSoBelow.Patch_RoofGrid_ABSyncAbove::Postfix", For.Rocks, "As above, So below II: the floor above follows; not while a map is made"),
            ("AsAboveSoBelow.Patch_EdificeGrid_ABRegister::Postfix", For.Rocks, "As above, So below II: the same"),
            ("AsAboveSoBelow.Patch_EdificeGrid_ABSeeBelowDirty::Postfix", For.Rocks, "As above, So below II: what is seen of the floor below; looked at anew once"),
            ("AsAboveSoBelow.Patch_TerrainGrid_ABLandformWriteProbe::Prefix", For.Floors, "As above, So below II: only counts, when asked to"),
            ("AsAboveSoBelow.Patch_TerrainGrid_ABBandScopeGuard::Prefix", For.Floors, "As above, So below II: only while it dresses a floor"),
            ("AsAboveSoBelow.ABFoundationFinish::Prefix", For.Floors, "As above, So below II: only for floors somebody builds"),
            ("AsAboveSoBelow.ABFoundationFinish::Postfix", For.Floors, "As above, So below II: the same"),
            ("AsAboveSoBelow.Patch_TerrainGrid_ABKeepWallTopUnder::Prefix", For.Floors, "As above, So below II: the same"),
            ("AsAboveSoBelow.Patch_TerrainGrid_ABKeepWallTopUnder::Postfix", For.Floors, "As above, So below II: the same"),
            ("AsAboveSoBelow.ABFoundationRemoval::Postfix", For.Floors, "As above, So below II: only where a foundation goes"),
            ("AsAboveSoBelow.ABGravshipGround::Postfix", For.Floors, "As above, So below II: only on a gravship"),
            ("AsAboveSoBelow.Patch_TerrainGrid_ABSeeBelowDirty::Postfix", For.Floors, "As above, So below II: what is seen of the floor below; looked at anew once"),
            ("AsAboveSoBelow.Patch_TerrainGrid_ABStackedCell::Postfix", For.Floors, "As above, So below II: where one can walk between floors; looked at anew once"),
            ("Replace_Stuff.OverMineable.UnFogFix::Postfix", For.Floors, "Replace Stuff: only where a plan lies in the fog"),
            ("VEF.Maps.VanillaExpandedFramework_TerrainGrid_SetTerrain::Prefix", For.Floors, "Vanilla Expanded Framework: only ground that does something (put down one by one)"),
            ("VEF.Maps.VanillaExpandedFramework_TerrainGrid_SetTerrain::Postfix", For.Floors, "Vanilla Expanded Framework: the same"),
            ("BiomesCore.Locations.Patches.TerrainGrid_SetTerrain_Patch::Prefix", For.Floors, "Biomes! Core: not while a map is made"),
            ("BiomesCore.Locations.Patches.TerrainGrid_SetTerrain_Patch::Postfix", For.Floors, "Biomes! Core: the same"),
            ("ReGrowthCore.Patch_TerrainGrid_SetTerrain::Postfix", For.Floors, "ReGrowth 2: where rain splashes; worked out for the whole map when it is ready"),
            ("VehicleRaidFramework.Patch_SeaNavigationTerrainChanged::Postfix", For.Floors, "VehicleRaid Framework: forgets the ways of ships; once is enough"),
            ("FieldTents.TentObserveFloorDestinationChanges::Postfix", For.Floors, "Field Tents: only in a tent"),
            ("FieldTents.TentForgetReplacedFloor::Postfix", For.Floors, "Field Tents: floors somebody laid; there are none yet"),
            ("DubsBadHygiene.Patches.HarmonyPatches+H_DoTerrainChangedEffects::Postfix", For.Floors, "Dubs Bad Hygiene: its areas of water; told of every tile where water comes or goes"),
            // ---------------- a rock is taken away while a map is made, because another kind takes its place
            ("VEF.Buildings.VanillaExpandedFramework_Building_Destroy_Patch::Prefix", For.Gone, "Vanilla Expanded Framework: what hangs on a wall; rock with a building beside it is changed one by one"),
            ("VEF.Graphics.OverlayDrawer_DisposeHandle_Patch::Postfix", For.Gone, "Vanilla Expanded Framework: signs drawn over a thing; rock has none"),
            ("VEF.Buildings.VanillaExpandedFramework_ListerBuildings_Remove_Patch::Postfix", For.Gone, "Vanilla Expanded Framework: rock isn't in that list"),
            ("VanillaGravshipExpanded2.VanillaGravshipExpanded2_Building_Destroy_Patch::Prefix", For.Gone, "Vanilla Gravship Expanded 2: draws a lot for each building that goes, for what is left of wrecks; the lots are counted"),
            ("VanillaGravshipExpanded2.VanillaGravshipExpanded2_Building_Destroy_Patch::Postfix", For.Gone, "Vanilla Gravship Expanded 2: only for what is destroyed in a fight"),
            ("EmergencyForceField.Patch_Building_Destroy::Prefix", For.Gone, "Emergency Force Field: only where a field is"),
            ("EmergencyForceField.Patch_Building_Destroy::Postfix", For.Gone, "Emergency Force Field: the same"),
            ("EmergencyForceField.Patch_EdificeGrid_Register::DeRegisterPostfix", For.Gone, "Emergency Force Field: only for its barriers"),
            ("ReGrowthCore.Building_DeSpawn_Patch::Prefix", For.Gone, "ReGrowth 2: space rock and snow on walls"),
            ("VanillaPsycastsExpanded.GenRadialCached::DeSpawn_Prefix", For.Gone, "Vanilla Psycasts Expanded: only what somebody has asked about"),
            ("CombatExtended.HarmonyCE.Harmony_Thing_DeSpawn::Prefix", For.Gone, "Combat Extended: only ammunition, weapons and medicine"),
            ("Hospitality.Patches.Thing_SpawnSetupPatch+DeSpawn::Prefix", For.Gone, "Hospitality: only what guests use"),
            ("CWE.HarmonyPatches.Patch_Thing_Destroy_ModuleInstanceState::Prefix", For.Gone, "Custom Weapons Expanded: only weapons"),
            ("CWE.HarmonyPatches.Patch_Thing_Destroy_ModuleInstanceState::Postfix", For.Gone, "Custom Weapons Expanded: the same"),
            ("CWE.HarmonyPatches.Patch_ProjectileLifecycle_Destroy::Postfix", For.Gone, "Custom Weapons Expanded: only shots"),
            ("VehicleRaidFramework.Patch_VRF_VehicleDestroyedCaches::Prefix", For.Gone, "VehicleRaid Framework: only vehicles"),
            ("VehicleRaidFramework.VehicleMapFramework.Patch_VRF_InteriorStructureDespawn::Prefix", For.Gone, "VehicleRaid Framework: what is inside vehicles; there are none yet"),
            ("VehicleRaid.HoverCombatProjection+DespawnPatch::Prefix", For.Gone, "VehicleRaid Framework: counts how deep it is"),
            ("VehicleRaid.HoverCombatProjection+DespawnPatch::Finalizer", For.Gone, "VehicleRaid Framework: the same"),
            ("ThornHive.V13.BroodDestroyed::Postfix", For.Gone, "Thorn Hive: only its creatures"),
            ("ThornHive.V13.HiveDepthDespawnRefresh::Prefix", For.Gone, "Thorn Hive: only its hives"),
            ("MoreDoorVariants.ArchwayDoorEdificeDeregisterPatch::Postfix", For.Gone, "More Door Variants: only for archways and doors"),
            ("AdaptiveStorage.HarmonyPatches.DeregisteredAtThingGridEvent::Transpiler", For.Gone, "Adaptive Storage: only items"),
            ("FieldTents.TentObserveInteriorChanges::Postfix", For.Gone, "Field Tents: only in a tent"),
            ("FieldTents.TentShapeThingGrid::Prefix", For.Gone, "Field Tents: only for tents"),
            ("Replace_Stuff.NoAttachedBuildings::Prefix", For.Gone, "Replace Stuff: only for its own frames"),
            ("AsAboveSoBelow.Patch_Thing_ABPlannedLandingDestroying::Prefix", For.Gone, "As above, So below II: only for planned stairs"),
            ("AsAboveSoBelow.Patch_Thing_ABPlannedLandingDestroying::Finalizer", For.Gone, "As above, So below II: the same"),
            ("AsAboveSoBelow.Patch_Building_ABPlannedLandingFrameDespawn::Prefix", For.Gone, "As above, So below II: the same"),
            ("AsAboveSoBelow.ABForwardLean+InvalidateDespawnedFocus::Prefix", For.Gone, "As above, So below II: only where somebody aims from"),
            ("AsAboveSoBelow.Patch_EdificeGrid_ABDeRegister::Postfix", For.Gone, "As above, So below II: the floor above follows; not while a map is made"),
            ("AsAboveSoBelow.Patch_EdificeGrid_ABSeeBelowDirtyRemove::Postfix", For.Gone, "As above, So below II: what is seen of the floor below; looked at anew once"),
            ("AsAboveSoBelow.ABGravshipRock::Postfix", For.Rocks | For.Gone, "As above, So below II: only on a gravship"),
            // ---------------- a thing is made, put on the map, listed there (while a map is made, for plants and rock only)
            ("AlphaMemes.AlphaMemes_Plant_SpawnSetup_Patch::SetPlantFertility", For.Plants, "Alpha Memes: only for plants somebody has sown"),
            ("GeneticRim.VanillaGeneticsExpanded_ThingWithComps_SpawnSetup::Postfix", Down, "Vanilla Genetics Expanded: only for a removed implant"),
            ("CWE.HarmonyPatches.Patch_WeaponConfiguration_Spawn::Postfix", Down, "Custom Weapons Expanded: only for weapons"),
            ("CWE.HarmonyPatches.Patch_ModuleRolls_GeneratedThings::Postfix", Down, "Custom Weapons Expanded: only for weapon parts"),
            ("CWE.HarmonyPatches.Patch_ThingMaker_MakeThing_RestoreStuffMaterial::Prefix", Down, "Custom Weapons Expanded: only for things made of a material"),
            ("PipeSystem.PipeSystem_Thing_SpawnSetup_Patch::Transpiler", Down, "Vanilla Expanded Framework: only for stacks above their limit"),
            ("VanillaPsycastsExpanded.GenRadialCached::SpawnSetup_Postfix", Down, "Vanilla Psycasts Expanded: forgets what it knew about the tiles around; nothing is known about a new map"),
            ("Vehicles.Patch_VehiclePathing::SpawnAndUpdateVehicleRegionsTranspiler", Down, "Vehicle Framework: where vehicles can go; worked out for the whole map when it is ready"),
            ("Vehicles.Patch_VehiclePathing::SetPositionAndUpdateVehicleRegions", Down, "Vehicle Framework: the same"),
            ("Vehicles.Patch_VehiclePathing::RecalculatePerceivedPathCostForVehicle", Down | For.Floors, "Vehicle Framework: the same"),
            ("Vehicles.Patch_VehiclePathing::MonitorThingGridRegisterStart", Down, "Vehicle Framework: a lock against its own helpers, which don't work on a map that isn't ready"),
            ("Vehicles.Patch_VehiclePathing::MonitorThingGridRegisterEnd", Down, "Vehicle Framework: the same"),
            ("Vehicles.Patch_VehiclePathing::DisableRegionUpdatingRockGen", For.Rocks, "Vehicle Framework: only switches its own upkeep off, before this step"),
            ("Vehicles.Patch_Construction::RegisterThingSpawned", Down, "Vehicle Framework: only for vehicles and people"),
            ("CombatExtended.HarmonyCE.Harmony_Thing_SpawnSetup::Postfix", Down, "Combat Extended: only people, weapons, clothes, medicine and flares"),
            ("CombatExtended.HarmonyCE.Harmony_Thing_Position::Transpiler", Down, "Combat Extended: only the same, when they move"),
            ("CombatExtended.HarmonyCE.Harmony_ThingOwner_NotifyAdded_Patch::Postfix", Down, "Combat Extended: only for what somebody carries"),
            ("Hospitality.Patches.Thing_SpawnSetupPatch+SpawnSetup::Postfix", Down, "Hospitality: only for vending machines"),
            ("VehicleRaidFramework.VehicleMapFramework.Patch_VRF_InteriorStructureSpawn::Postfix", Down, "Vehicle Raid Framework: forgets what it knew about the inside of a vehicle"),
            ("VehicleRaidFramework.VehicleMapFramework.Patch_VMF_EvacuatedCrewSpawn::Postfix", Down, "Vehicle Raid Framework: only for people"),
            ("VehicleRaid.HoverCombatProjection+PositionWritePatch::Prefix", Down, "Vehicle Raid Framework: only vehicles in the air"),
            ("VehicleRaid.HoverCombatProjection+PositionWritePatch::Finalizer", Down, "Vehicle Raid Framework: the same"),
            ("ThornHive.V13.HiveDepthSpawnRefresh::Postfix", Down, "Insectoids: Lore Realized: only for hives and cocoons"),
            ("ThornHive.V13.CombatExtendedBrood::Prefix", Down, "Insectoids: Lore Realized: only for egg sacs that are shot"),
            ("ThornHive.V13.CombatExtendedBrood::Finalizer", Down, "Insectoids: Lore Realized: the same"),
            ("ThornHive.V13.CombatExtendedBrood::Transpiler", Down, "Insectoids: Lore Realized: the same"),
            ("DubsBadHygiene.Patches.HarmonyPatches_Plumbing::SludgeSpawnSetup_Prefix", Down, "Dubs Bad Hygiene: only for sludge in an old save"),
            ("ReGrowthCore.GenSpawn_Spawn_Patch::Prefix", Down, "ReGrowth 2: only while a meteorite comes down"),
            ("ReGrowthCore.Building_SpawnSetup_Patch::Postfix", For.Rocks, "ReGrowth 2: only space rock, and walls (those are put down one by one)"),
            ("ReBuildDoorsAndCorners.Building_SpawnSetup_Patch::Postfix", For.Rocks, "ReBuild: only for its own walls"),
            ("MechanoidRepurposing.Patch_Building_SpawnSetup_DefaultPaint::Postfix", For.Rocks, "Mechanoid Repurposing: only what can be painted (put down one by one)"),
            ("MechanoidHiveStyle.Patch_Building_SpawnSetup_StylePaint::Postfix", For.Rocks, "Mechanoid Hive Style: the same"),
            ("KT_DropPodRetexture.Building_SpawnSetup_Patch::Postfix", For.Rocks, "Drop Pod Retexture: only drop pods"),
            ("VehicleMapFramework.VMF_HarmonyPatches.Patch_GenSpawn_Spawn::Prefix", Down, "Vehicle Map Framework: only what flies"),
            ("VehicleMapFramework.VMF_HarmonyPatches.Patch_GenSpawn_Spawn_CE::Prefix", Down, "Vehicle Map Framework: the same"),
            ("VehicleMapFramework.VMF_HarmonyPatches.Patch_GenSpawn_Spawn_Rimatomics::Prefix", Down, "Vehicle Map Framework: the same"),
            ("VehicleMapFramework.VMF_HarmonyPatches.Patch_ThingOwner_NotifyAdded::Postfix", Down, "Vehicle Map Framework: only for what a vehicle carries"),
            ("FortifiedVF.Patch_VehicleSkyfallerSpawn::Prefix", Down, "Fortified Features Framework: only for vehicles from the sky"),
            ("FortifiedVF.Patch_VehicleSkyfallerSpawn::Postfix", Down, "Fortified Features Framework: the same"),
            ("Fortified.Patch_Replace::Prefix", Down, "Fortified Features Framework: only for people"),
            ("Fortified.Patch_ReplaceBuilding::Prefix", Down, "Fortified Features Framework: only for kinds it marks (put down one by one)"),
            ("Replace_Stuff.NewThing.TransferSettings::Prefix", Down, "Replace Stuff: only for a building put in the place of another"),
            ("Replace_Stuff.NewThing.TransferSettings::Postfix", Down, "Replace Stuff: the same"),
            ("VanillaFurnitureExpandedFactory.GenSpawn_Spawn_Patch::Postfix", Down, "Vanilla Furniture Expanded - Factory: only for items on a conveyor"),
            ("VFEPirates.GenSpawn_Spawn_Patch::Prefix", Down, "Vanilla Factions Expanded - Pirates: only keeps its warcaskets from lying around"),
            ("VanillaGravshipExpanded2.GenSpawn_Spawn_Patch::Prefix", Down, "Vanilla Gravship Expanded 2: only for enemies in a vacuum"),
            ("DMSSR.Buildings.Patch_ReversalEngine_IncomingLanding::Prefix", Down, "The Dead Man's Switch - Synthriada: only for what comes from the sky"),
            ("FieldTents.TentShapeSpawnWipes::Prefix", Down, "Field Tents: only for tents"),
            ("FieldTents.TentObserveInteriorChanges::Postfix", Down, "Field Tents: only in a tent"),
            ("FieldTents.TentShapeThingGrid::Prefix", Down, "Field Tents: only for tents"),
            ("FieldTents.TentObserveRoofChanges::Postfix", For.Rocks, "Field Tents: only over a tent"),
            ("AlphaBooks.AlphaBooks_ThingMaker_MakeThing_Patch::HandleCraftModifications", Down, "Alpha Books: only while somebody finishes a building"),
            ("ReplaceLib.ThingMaker_MakeThing::Prefix", Down, "ReplaceLib: one of each kind is made the game's way first, and a kind that turns into another one is left to the game"),
            ("MAP_MechanoidMechanitor.LaserTargetPositionPatch::Postfix", Down, "Mechanoid Mechanitor: only for people and machines"),
            ("MoreDoorVariants.FleshmassDoorPawnEntryPatch::Prefix", Down, "More Door Variants: only for people"),
            ("MoreDoorVariants.FleshmassDoorPawnEntryPatch::Postfix", Down, "More Door Variants: the same"),
            ("MoreDoorVariants.ArchwayDoorEdificeRegisterPatch::Postfix", For.Rocks, "More Door Variants: only for archways and doors"),
            ("AdaptiveStorage.HarmonyPatches.RegisteredAtThingGridEvent::Transpiler", Down, "Adaptive Storage Framework: only for items"),
            ("VEF.Things.VanillaExpandedFramework_ThingOwner_NotifyAdded_Patch::Prefix", Down, "Vanilla Expanded Framework: only for what burns when it is carried"),
            ("ReGrowthCore.Patch_RoofGrid_SetRoof::Postfix", For.Rocks, "ReGrowth 2: where rain splashes; worked out for the whole map when it is ready"),
            ("ReBuildDoorsAndCorners.RoofGrid_SetRoof_Patch::Postfix", For.Rocks, "ReBuild: the light behind glass walls; there are none yet"),
            ("VanillaGravshipExpanded.RoofGrid_SetRoof_Patch::Postfix", For.Rocks, "Vanilla Gravship Expanded: only for its own roofs"),
            ("EmergencyForceField.Patch_RoofGrid_SetRoof::Prefix", For.Rocks, "Emergency Force Field: only where a field is"),
            ("EmergencyForceField.Patch_RoofGrid_SetRoof::Postfix", For.Rocks, "Emergency Force Field: the same"),
            ("EmergencyForceField.Patch_EdificeGrid_Register::RegisterPostfix", For.Rocks, "Emergency Force Field: the same"),
            ("ReGrowthCore.GenStep_ScatterLumpsMineable_ScatterAt_Patch::Postfix", For.Rocks, "ReGrowth 2: only for asteroids, which have a step of their own"),
            ("BiomesCore.Patches.GenStep_ScatterLumpsMineable_OrePreferredBiome::Prefix", For.Rocks, "Biomes! Framework: which ore is where; see OwnOre"),
            ("BiomesCaverns.Patches.GenStep_RocksFromGrid_Generate_Patch::Prefix", For.Rocks, "Biomes! Caverns: makes the rock of a cavern itself; asked first"),

            // ---------------- what walking costs: asked of the game's function with these changes in it, by several cores. They only look; none writes anything
            ("VFESecurity.PathGrid_CalculatedCostAt_Patch::Transpiler", Down | For.Costs, "Vanilla Furniture Expanded - Security: sunken barriers"),
            ("VanillaRacesExpandedInsector.PathGrid_CalculatedCostAt_Patch::Transpiler", Down | For.Costs, "Vanilla Races Expanded - Insector: only for a step somebody takes"),
            ("Fortified.Patch_PathGrid_CalculatedCostAt_Floating::Prefix", Down | For.Costs, "Fortified Features Framework: what floats"),
            ("VehicleRaid.VehicleHover_PathGridCost_Patch::Transpiler", Down | For.Costs, "Vehicle Raid Framework: nobody bumps into a vehicle in the air"),
            ("MechanoidRepurposing.Patch_PathGrid_CalculatedCostAt_Step::Postfix", Down | For.Costs, "Mechanoid Repurposing: only for a step somebody takes"),
            ("DMSSR.Buildings.Patch_PathGrid_CalculatedCostAt_ReversalEngine::Postfix", Down | For.Costs, "The Dead Man's Switch - Synthriada: tiles an engine blocks"),
            ("WooTech.Field.BastionGrid+Wall::Postfix", Down | For.Costs, "WooTech Industries: shield walls"),

            // ---------------- which things are listed: the changed function is asked, by several cores
            ("VanillaPsycastsExpanded.HarmonyPatches.ListerThings_EverListable_Patch::Postfix", For.Regions, "Vanilla Psycasts Expanded: three sorts of its effects"),
            ("CombatExtended.HarmonyCE.Harmony_ListerThings_AllowSavingGas::Postfix", For.Regions, "Combat Extended: gas"),

            // ---------------- which plants can grow where: depends on the ground, its fertility and whether it is polluted, and that is what is asked once for each sort of ground
            ("AlphaBiomes.AlphaBiomes_PlantUtility_CanEverPlantAt_Patch::DetectMaxFertility", For.Growing, "Alpha Biomes: too fertile"),
            ("ReGrowthCore.CanEverPlantAt_Patch::Postfix", For.Growing, "ReGrowth 2: only on certain ground"),
            ("BiomesCore.HarmonyUtility::Patch_CanEverPlantAt", For.Growing, "Biomes! Framework: the same"),
            ("ReGrowthCore.FertilityGrid_CalculateFertilityAt_Patch::Transpiler", For.Growing, "ReGrowth 2: ground that is more fertile in some biomes; only looks"),
            ("DubsBadHygiene.Patches.HarmonyPatches_Fertilizer+H_CalculateFertilityAt::PostFix", For.Growing, "Dubs Bad Hygiene: water and fertilizer; only looks"),
            ("BiomesCore.Patches.WildPlantSpawner_CalculatePlantsWhichCanGrowAt::Prefix", For.Growing, "Biomes! Framework: see Caves"),
            ("BiomesPrehistoric.PlantSpawnerPatch::Postfix", For.Growing, "Biomes! Prehistoric: see Grown"),
            ("AsAboveSoBelow.Patch_WildPlantSpawner_ABReadFloor::Transpiler", For.Growing, "As above, So below II: counts one floor only; done here too (PlantsFloors)"),
            ("AsAboveSoBelow.ABBandedGeneration+Patch_WildPlantSpawner_ABSkipDoomedBands::Prefix", For.Growing, "As above, So below II: nothing grows where the floors come later; the same"),
            ("AsAboveSoBelow.Patch_Plant_ABCountSpawn::Postfix", For.Plants, "As above, So below II: counts the plants of each floor; they are added there"),
            ("AsAboveSoBelow.Patch_MapCellsInRandomOrder_ABBandScope::Prefix", For.Order, "As above, So below II: another list while it works on one floor; asked for in that case"),
            ("AsAboveSoBelow.ABNativePortalKernel::Rewrite", For.Search, "As above, So below II: stairs in the search for a way; done here too (PathFloors)"),
            ("AsAboveSoBelow.Patch_GetTerrain_ABRockChunkScope::Prefix", For.Growing, "As above, So below II: only while it puts loose rock on one floor"),
            ("Vehicles.Patch_VehiclePathing::DeSpawnAndUpdateVehicleRegionsTranspiler", For.Gone, "Vehicle Framework: where vehicles can go; worked out for the whole map when it is ready"),
            ("Vehicles.Patch_VehiclePathing::SetTerrainAndUpdateVehiclePathCosts", For.Floors, "Vehicle Framework: the same; not while a map is made"),
            ("Vehicles.Patch_VehiclePathing::MonitorThingGridDeregisterStart", For.Gone, "Vehicle Framework: a lock against its own helpers, which don't work on a map that isn't ready"),
            ("Vehicles.Patch_VehiclePathing::MonitorThingGridDeregisterEnd", For.Gone, "Vehicle Framework: the same"),
            ("AsAboveSoBelow.ABForwardLean+InvalidateMovedFocus::Prefix", Down, "As above, So below II: only where somebody aims from"),
            ("Vehicles.Patch_Combat::ProjectileMapToWorld", For.Gone, "Vehicle Framework: only shots"),
            ("Fortified.Patch_SeaPlatformStructureChanged::Postfix", For.Floors, "Fortified Features Framework: only on its platforms at sea, which have a map of their own"),
            ("TabulaRasa.Patch_WildPlantSpawner_CheckSpawnWildPlantAt::Prefix", For.Growing, "Tabula Rasa: only beside things that keep plants away; see the condition"),

            // ---------------- saves. (The first plant written is compared with what the game writes; if a mod adds a line to it, the game writes all of them)
            ("SaveGameCompatibility.ExposeDataPatch::Transpiler", For.Saving, "Adaptive Storage Framework: old shelves"),
            ("SaveGameCompatibility.BackCompatibilityPatch::GetBackCompatibleType", For.Saving, "Adaptive Storage Framework: the same"),
            ("AdaptiveStorage.HarmonyPatches.SaveGameCompatibility::GetBackCompatibleType", For.Saving, "Adaptive Storage Framework: the same"),
            ("VehicleMapFramework.VMF_HarmonyPatches.Patch_Thing_ExposeData::Postfix", For.Saving, "Vehicle Map Framework: where somebody is heading in another map; plants and dirt go nowhere"),
            ("MoreDoorVariants.MetalDoorLegacyStuffPatch::Prefix", For.Saving, "More Door Variants: old doors"),
            ("VehicleRaid.Patch_HoverInstance_ExposeData::Prefix", For.Saving, "Vehicle Raid Framework: vehicles"),
            ("VehicleRaid.Patch_HoverInstance_ExposeData::Finalizer", For.Saving, "Vehicle Raid Framework: the same"),
            ("VehicleRaid.Patch_HoverInstance_InitializeComps::Postfix", For.Saving, "Vehicle Raid Framework: the same"),
            ("VehicleRaid.HoverPawnParachute_LoadType_Patch::Postfix", For.Saving, "Vehicle Raid Framework: parachutes"),
            ("ReGrowthCore.CompressibilityDeciderUtility_IsSaveCompressible_Patch::Postfix", For.Saving, "ReGrowth 2: rock that has to be written in full; asked of the game for each"),
            ("VEF.VanillaExpandedFramework_BackCompatibility_GetBackCompatibleType_Patch::Prefix", For.Saving, "Vanilla Expanded Framework: old names of abilities"),
            ("MedievalOverhaul.Patches.BackCompatibile_GetBackCompatibleType::Prefix", For.Saving, "Medieval Overhaul: old names of tents"),
            ("Fortified.Patch_BackCompatibility_GetBackCompatibleType::Postfix", For.Saving, "Fortified Features Framework: names nobody knows"),
            ("DubsBadHygiene.Patches.HarmonyPatches+H_GetBackCompatibleType::Prefix", For.Saving, "Dubs Bad Hygiene: old radiators"),

            // ---------------- the colony
            ("VehicleMapFramework.VMF_HarmonyPatches.Patch_ResourceCounter_UpdateResourceCounts::Postfix", For.Stock, "Vehicle Map Framework: adds what lies in vehicles, after the count"),
            ("VanillaFurnitureExpandedFactory.ResourceCounter_UpdateResourceCounts_Patch::Postfix", For.Stock, "Vanilla Furniture Expanded - Factory: adds what lies on conveyors, after the count"),
            ("MAP_MechanoidMechanitor.MechFusionFirePathingGridPatch::Postfix", For.Ways, "Mechanoid Mechanitor: only for ways of its own sort, and those are the game's anyway"),
            ("SyntheticPersonality.ChassisWorldCandidate::Postfix", For.Reuse, "The Dead Man's Switch - Synthetic: the changed question is asked for each"),
            ("AdaptiveStorage.HarmonyPatches.StoreUtilityPatches+PreventStorageLookupFaster::Prefix", For.Storage, "Adaptive Storage Framework: says no when a shelf is full; asked by the search itself"),
            ("Hospitality.Patches.StoreUtility_Patch+TryFindBestBetterNonSlotGroupStorageFor::Prefix", For.Storage, "Hospitality: guests use the storage of their hosts; for guests nothing is left out"),
            ("Hospitality.Patches.ThingFilter_Patch+ThingFilter_Allows_Patch::Prefix", For.Accept, "Hospitality: guest beds; see AskGame"),
            ("ImplantSalvage.StorageSettings_AllowedToAccept_Patch::Postfix", For.Accept, "Implant Salvage: bodies with implants; see AskGame"),
            ("BiomesCaverns.Patches.BeautyUtility_CellBeauty_Patch::Transpiler", For.Beauty, "Biomes! Caverns: only in caverns; see OwnBeauty"),
            ("ThornHive.V13.PersonalCellBeauty::Prefix", For.Beauty, "Insectoids: Lore Realized: only for some; see OwnBeauty"),
            ("FieldTents.TentDistrictGroups::Prefix", For.Rooms, "Field Tents: only on a map with a tent; see Tents"),
            ("FieldTents.TentDistrictReuse::Postfix", For.Rooms, "Field Tents: the same"),
            ("ReGrowthCore.PollutionGrid_SetPolluted_Patch::Postfix", For.Dirt, "ReGrowth 2: draws the place again; a new map isn't drawn yet"),
            ("ReGrowthCore.Patch_DoCellSteadyEffects::Transpiler", For.Weather, "ReGrowth 2: glitter in the cold; see Glitters"),
            ("VanillaFurnitureExpandedFactory.SteadyEnvironmentEffects_TryDoDeteriorate_Patch::Postfix", For.Weather, "Vanilla Furniture Expanded - Factory: what lies on conveyors; see Weathers"),

            // ---------------- drawing
            ("SmashTools.CameraView::CameraPreviewViewRect", For.Drawing | For.Moving, "Vehicle Framework: only while its own preview is open, and then the whole map is in view"),
            ("SmashTools.CameraController::CameraViewRenderInRect_MapMesh_Runtime", For.Drawing, "Vehicle Framework: a second camera; what it sees is made as well (see SecondView)"),
            ("SmashTools.CameraController::CameraViewRenderInRectTranspiler_Thing_Runtime", For.Moving, "Vehicle Framework: a second camera"),
            ("VehicleMapFramework.VMF_HarmonyPatches.Patch_MapDrawer_ViewRect::Transpiler", For.Drawing, "Vehicle Map Framework: the inside of a vehicle; small maps are drawn the game's way (see Small)"),
            ("VehicleMapFramework.VMF_HarmonyPatches.Patch_MapDrawLayer_FinalizeMesh::Prefix", For.Drawing | For.Cores, "Vehicle Map Framework: the same; for other maps it only looks"),
            ("ReGrowthCore.TerrainGrid_GetMaterial_Patch::Prefix", For.Cores, "ReGrowth 2: ground that looks different in some biomes; each picture is asked for by the main thread first"),
            ("FieldTents.TentPrepareVisualState::Prefix", For.Drawing, "Field Tents: makes its tents ready"),
            ("VehicleMapFramework.VMF_HarmonyPatches.Patch_StoreUtility_TryFindBestBetterNonSlotGroupStorageFor::Postfix", For.Way, "Vehicle Map Framework: storage in vehicles standing on the map as well; with one there the game looks for itself (Carriers)"),
            ("Hospitality.Patches.JobDriver_Patch+DriverTick::Transpiler", For.Ticks, "Hospitality: notes who is at work just now; noted here too (JobChecks.Note)"),
            ("MechanoidRepurposing.Patch_Pawn_JobTracker_JobTrackerTick_MimicViewer::Prefix", For.Ticks, "Mechanoid Repurposing: notes who is looking; noted here too (JobChecks.Note)"),
            ("MechanoidRepurposing.Patch_Pawn_JobTracker_JobTrackerTick_MimicViewer::Finalizer", For.Ticks, "Mechanoid Repurposing: and takes it back"),
            ("VehicleMapFramework.VMF_HarmonyPatches.Patch_StoreUtility_TryFindBestBetterStorageFor::Postfix", For.Way, "Vehicle Map Framework: the same"),
            ("VehicleMapFramework.VMF_HarmonyPatches.Patch_StoreUtility_TryFindBestBetterStorageFor::Transpiler", For.Way, "Vehicle Map Framework: the same"),
            ("VehicleMapFramework.VMF_HarmonyPatches.Patch_StoreUtility_TryFindBestBetterStoreCellFor::Postfix", For.Way, "Vehicle Map Framework: the same"),
            ("VehicleMapFramework.VMF_HarmonyPatches.Patch_StoreUtility_TryFindBestBetterStoreCellForWorker::Prefix", For.Way, "Vehicle Map Framework: the same"),
            ("FieldTents.TentRenderStaticFleck::Prefix", For.Moving, "Field Tents: smoke inside a tent; on a map with a tent the game draws all of it"),
            ("FieldTents.TentRenderStaticFleck::Finalizer", For.Moving, "Field Tents: the same"),
            ("VehicleMapFramework.VMF_HarmonyPatches.Patch_Pawn_ProcessPostTickVisuals::Transpiler", For.Moving, "Vehicle Map Framework: where somebody in a vehicle stands on the map outside"),
            ("Vehicles.Patch_Rendering::ProcessVehiclePostTickVisuals", For.Moving, "Vehicle Framework: vehicles turn in their own way; they are done in every picture"),
            ("AsAboveSoBelow.Patch_CameraDriver_ABClipViewToBand::Postfix", For.Moving, "As above, So below II: only the floor looked at is in view; asked through the game, so it counts here too"),
            ("AsAboveSoBelow.ABStackedCull+FloorWalk::Prefix", For.Moving, "As above, So below II: only notes that things are being drawn"),
            ("AsAboveSoBelow.ABStackedCull+FloorWalk::Finalizer", For.Moving, "As above, So below II: the same"),
            ("AsAboveSoBelow.Patch_DynamicDrawManager_ABStacked::Postfix", For.Moving, "As above, So below II: draws the floors below afterwards"),
            ("AsAboveSoBelow.Patch_DynamicDrawManager_ABCombatRelay::Postfix", For.Moving, "As above, So below II: shots between floors, afterwards"),
            ("FieldTents.TentHideDynamicContents::Transpiler", For.Moving, "Field Tents: leaves out what is in a closed tent"),
            ("CombatExtended.Compatibility.VGECompat.DynamicDrawManager_DrawDynamicThings_Patch::Postfix", For.Moving, "Combat Extended: draws turrets of gravships on top"),
            ("VanillaGravshipExpanded.DynamicDrawManager_DrawDynamicThings_Patch::Postfix", For.Moving, "Vanilla Gravship Expanded: the same"),
            ("VehicleRaid.HoverRopeMapDrawPatch::Postfix", For.Moving, "Vehicle Raid Framework: draws ropes on top"),
            ("VehicleRaid.HoverParachuteRendering_Culling_Patch::Postfix", For.Moving, "Vehicle Raid Framework: what is in view although it stands elsewhere, after the game has looked"),
            ("VehicleRaid.HoverRopeCullingPatch::Postfix", For.Moving, "Vehicle Raid Framework: the same"),
            ("VehicleRaid.VehicleHover_DrawDynamicThings_Patch::Postfix", For.Moving, "Vehicle Raid Framework: the same"),
            ("CH4AcKO3.ImmersionCore.Vfx.VfxPrimitives::DrawDynamicThings_Postfix", For.Moving, "Vehicle Physics: draws smoke on top"),
            ("CH4AcKO3.VehicleTurretStabilizer.VehicleTrackMarkRenderer::DrawDynamicThings_Postfix", For.Moving, "Vehicle Physics: draws tracks on top"),
        };
        static readonly Dictionary<string, For> where = known.Concat(OfPeople()).Concat(OfMaps()).GroupBy(k => k.change).ToDictionary(g => g.Key, g => g.Select(x => x.where).Aggregate((a, b) => a | b));
        public static int Known => where.Count;

        // conditions: a line of the table counts only if this is true
        static readonly Dictionary<string, Func<bool>> only = new Dictionary<string, Func<bool>>
        {
            // some thing in the game keeps plants away from its tile: then the game has to look at every tile
            ["AsAboveSoBelow.ABNativePortalKernel::Rewrite"] = () => PathFloors.Ready(),
            ["AsAboveSoBelow.Patch_WildPlantSpawner_ABReadFloor::Transpiler"] = () => PlantsFast.FloorsKnown(), ["AsAboveSoBelow.ABBandedGeneration+Patch_WildPlantSpawner_ABSkipDoomedBands::Prefix"] = () => PlantsFast.FloorsKnown(), ["AsAboveSoBelow.Patch_Plant_ABCountSpawn::Postfix"] = () => PlantsFast.FloorsKnown(),
            ["TabulaRasa.Patch_WildPlantSpawner_CheckSpawnWildPlantAt::Prefix"] = () => !DefDatabase<ThingDef>.AllDefsListForReading.Any(d => Marked(d, "TabulaRasa.DefModExt_PreventPlantSpawns")),
            ["BiomesPrehistoric.PlantSpawnerPatch::Postfix"] = () => { Look(); return leaveOut != null; },
            ["FieldTents.TentDistrictGroups::Prefix"] = () => { Look(); return tents != null; },
            ["FieldTents.TentDistrictReuse::Postfix"] = () => { Look(); return tents != null; },
            ["BiomesCaverns.Patches.BeautyUtility_CellBeauty_Patch::Transpiler"] = () => { Look(); return cavern != null; },
            ["ThornHive.V13.PersonalCellBeauty::Prefix"] = () => { Look(); return adapted != null; },
        };
        static readonly Dictionary<string, bool> met = new Dictionary<string, bool>();
        static bool Met(string change) { if (!only.TryGetValue(change, out var f)) { if (change.StartsWith("GeologicalLandforms.")) f = () => Lands; else if ((where[change] & For.People) == 0) return true; else f = () => ForPeople(change); } if (met.TryGetValue(change, out bool y)) return y; try { y = f(); } catch (Exception e) { y = false; Say(change + ": " + e.Message); } return met[change] = y; }
        static bool Marked(Def d, string extension) { var l = d.modExtensions; if (l != null) for (int i = 0; i < l.Count; i++) if (l[i]?.GetType().FullName == extension) return true; return false; }

        // how many lots does a change of another mod draw when a building goes? 0 none, -1 nobody knows
        internal static int LotsWhenGone(MethodInfo m)
        {
            if (NameOf(m) == "VanillaGravshipExpanded2.VanillaGravshipExpanded2_Building_Destroy_Patch::Prefix") return 1; if (Fine_(m, For.Gone)) return 0;
            try { foreach (var c in PatchProcessor.GetOriginalInstructions(m)) if (c.operand is MethodInfo x && x.DeclaringType == typeof(Rand)) return -1; } catch { return -1; } return 0;
        }
        static bool Fine_(MethodInfo m, For what) { Says(); return Fine_1(m, what); } static bool Fine_1(MethodInfo m, For what) => where.TryGetValue(NameOf(m), out var w) && (w & what) != 0;
        internal static string NameOf(MethodInfo m) => (m?.DeclaringType?.FullName ?? "?") + "::" + m?.Name;
        // does this change of another mod not matter in this place?
        internal static bool Fine(Patch p, For what) { Says(); return Fine__(p, what); } static bool Fine__(Patch p, For what) => what != For.Anything && where.TryGetValue(NameOf(p.PatchMethod), out var w) && (w & what) != 0 && Met(NameOf(p.PatchMethod));
        // Another mod can say itself which of its changes don't matter where: a class outside of any namespace named ForGoneToPlaid with a static list of texts named Fine, each like "Its.Class+Inner::Method = Rocks, Gone" (the names of For above)
        // ... and which of its functions take things from several tiles first and then do something to all of them (a list named TakesSeveral, each like "Its.Class::Method"; see Buried.cs)
        internal static IEnumerable<string> Careful()
        {
            var l = new List<string>(); foreach (var a in AppDomain.CurrentDomain.GetAssemblies()) try { if (!a.IsDynamic && a.GetType("ForGoneToPlaid", false) is Type t && AccessTools.Field(t, "TakesSeveral") is { IsStatic: true } f && f.GetValue(null) is IEnumerable<string> x) l.AddRange(x); } catch { } return l;
        }
        static bool toldBy; static void Says()
        {
            if (toldBy) return; lock (gate)
            {
                if (toldBy) return; foreach (var a in AppDomain.CurrentDomain.GetAssemblies()) try
                {
                    if (a.IsDynamic || !(a.GetType("ForGoneToPlaid", false) is Type t) || !(AccessTools.Field(t, "Fine") is { IsStatic: true } f) || !(f.GetValue(null) is IEnumerable<string> l)) continue;
                    foreach (var one in l) { int k = one.IndexOf('='); if (k < 0 || !Enum.TryParse<For>(one.Substring(k + 1), true, out var w)) continue; string n = one.Substring(0, k).Trim(); where[n] = where.TryGetValue(n, out var had) ? had | w : w; }
                }
                catch (Exception e) { Log.Warning("[Gone to Plaid] What " + a.GetName().Name + " says about its changes couldn't be read: " + e.Message); }
                toldBy = true;
            }
        }
        static readonly object gate = new object(); static readonly HashSet<string> fine = new HashSet<string>(), unknown = new HashSet<string>();
        // is this function changed by another mod in a way that matters in this place?
        public static bool Others(MethodBase m, For what)
        {
            var info = m == null ? null : Harmony.GetPatchInfo(m); if (info == null) return false; bool r = false; foreach (var l in new[] { info.Prefixes, info.Postfixes, info.Transpilers, info.Finalizers }) foreach (var p in l)
            {
                if (Optimizations.IsMine(p.owner) || OnlyPreviews(p)) continue; bool ok = Fine(p, what); if (!ok) r = true; if (what != For.Anything) lock (gate) (ok ? fine : unknown).Add(what + ": " + (m.DeclaringType?.Name ?? "?") + "." + m.Name + " (" + NameOf(p.PatchMethod) + ")");
            }
            return r;
        }

        // the mods that change it in a way that does matter
        internal static List<string> Unknown(MethodBase m, For what)
        {
            var l = new List<string>(); if (!Others(m, what)) return l; var i = Harmony.GetPatchInfo(m); foreach (var p in i.Prefixes.Concat(i.Postfixes).Concat(i.Transpilers).Concat(i.Finalizers)) if (!Optimizations.IsMine(p.owner) && !OnlyPreviews(p) && !Fine(p, what) && !l.Contains(p.owner)) l.Add(p.owner); return l;
        }

        // ================================================================ 2. they first; or this mod's piece stays as it is
        // (the fixes whose piece is a question somebody asks: whoever answers it first is right. If another mod has answered, the game leaves this mod's answer out by itself, as long as it is asked for later)
        static readonly HashSet<string> questions = new HashSet<string>
        {
            "QuickKin", "MapPieces", "WildGrowth", "ClustersNear", "PreviewRows", "StorageSearchPrune", "StorageBits", "Wealth", "ReachPieces", "WipeCheckFirst", "RelationsNoneNoAlloc", "MostImportantRelationNoAlloc", "RelationQuickNo", "ColonyKin", "KinNoAlloc", "KnowEachOtherNoAlloc", "ChildrenNoneNoAlloc", "EnemiesNearbyNoAlloc", "EnemyNear",
            "FireMarks", "FleeFireEarlyOut", "FriendlyFireCone", "HostilityTraitsFirst", "AutoUndraftFirstThreat", "GroupNews", "HerdCount", "LeanTiles", "LessRubbish", "MoodInOneGo", "NamesTaken", "OpenRoofFastCount", "PeopleAround", "QuickAnswers", "RegionDanger", "ScenarioStatFactorParts", "StyleTiles",
            "TrapReleaseDistanceFirst", "YoungstersCountNoCopy", "EnoughYet", "SameName", "ThingIdFast", "MapThingLimit", "WaterFreezeFirstCheck", "ReuseKnown", "RocksFast", "BeautyTiles", "LearningButton", "PathSearch",
        };
        // fixes that look for other mods themselves, or that only decide when the game's own code (with everybody's changes) is asked
        static readonly Dictionary<string, string> stays = new Dictionary<string, string>
        {
            ["QuickPeople"] = "each step looks for other mods itself and is left to the game if there are any", ["PeopleList"] = "stands in the place of the row of portraits only if the player wants it, and never beside Colony Groups", ["Once"] = "only puts a question off; the game's own code answers it",
            ["SpeedCaches"] = "keeps the last answer, with everybody's changes, for a moment", ["RoomTables"] = "keeps the last answer until a bed or a room changes", ["DistrictFlood"] = "looks for other mods itself, for each map", ["HivesFast"] = "looks for other mods itself", ["Density"] = "only leaves some out; the others are the game's", ["StockCount"] = "looks for other mods itself", ["ModCompat"] = "only leaves the middle of a step out when this mod has done it already",
        };
        // code of the game rewritten by another mod, where this mod's quick answer is right for the rewritten code too
        static readonly Dictionary<string, string> rewritten = new Dictionary<string, string>
        {
            ["RocksFast|GeologicalLandforms.Patches.Patch_RimWorld_GenStep_RocksFromGrid::Generate_Transpiler"] = "Geological Landforms: its roofs and its amount of ore are asked in the same places",
            ["EnoughYet|VEF.Cooking.VanillaExpandedFramework_WorkGiver_DoBill_TryFindBestBillIngredientsInSet_AllowMix_Patch::Transpiler"] = "Vanilla Expanded Framework: a dish that wants different ingredients. It takes less than the game would, so what isn't enough for the game isn't enough for it",
            ["WildGrowth|AsAboveSoBelow.Patch_WildPlantSpawner_ABReadFloor::Transpiler"] = "As above, So below II: each floor on its own; done here too (PlantsFast.FloorTick)",
            ["ClustersNear|AsAboveSoBelow.Patch_WildPlantSpawner_ABReadFloor::Transpiler"] = "As above, So below II: only the tiles of the same floor; done here too",
            ["PathSearch|AsAboveSoBelow.ABNativePortalKernel::Rewrite"] = "As above, So below II: stairs in the search for a way; done here too (PathFloors)",
            ["ReachPieces|VehicleMapFramework.VMF_HarmonyPatches.Patch_Reachability_CanReach::Transpiler"] = "Vehicle Map Framework: somebody in a vehicle counts as being on the map outside. Walls are the same for him",
        };
        internal enum Verdict { Aside, After, Stays }
        // single pieces of a larger fix that look for other mods themselves
        static readonly HashSet<string> alone = new HashSet<string> { "Making|World.NaturalRockTypesIn" };
        internal static Verdict About(string fix, HarmonyLib.Patches info, MethodBase m)
        {
            if (fix == null) return Verdict.Aside; if (stays.ContainsKey(fix) || m != null && alone.Contains(fix + "|" + m.DeclaringType?.Name + "." + m.Name)) return Verdict.Stays; if (!questions.Contains(fix)) return Verdict.Aside; foreach (var p in info.Transpilers) if (!Optimizations.IsMine(p.owner) && !(rewritten.ContainsKey(fix + "|" + NameOf(p.PatchMethod)) && (!where.ContainsKey(NameOf(p.PatchMethod)) || Met(NameOf(p.PatchMethod))))) return Verdict.Aside; return Verdict.After;
        }
        public static int later;
        // this mod's answers to this question behind those of everybody else
        internal static void GoLast(Harmony mine, MethodBase m, HarmonyLib.Patches info, IEnumerable<Patch> ours)
        {
            int low = info.Prefixes.Where(p => !Optimizations.IsMine(p.owner)).Select(p => p.priority).DefaultIfEmpty(Priority.Last).Min(); foreach (var p in ours) { if (p.priority < low) continue; mine.Unpatch(m, p.PatchMethod); mine.Patch(m, prefix: new HarmonyMethod(p.PatchMethod) { priority = low - 1, before = Array.Empty<string>(), after = p.after }); later++; }
        }

        // ================================================================ 3. theirs is done as well
        static bool looked; static Type tents; static Func<Map, bool> cavern; static AccessTools.FieldRef<bool> adapted; static Action<List<ThingDef>> leaveOut; static bool caves, glitter, beds, bodies, vehicleMaps;
        static bool Has(string change) => present.Contains(change); static readonly HashSet<string> present = new HashSet<string>();
        // which of the known changes are in the game, and the pieces of the other mods that are asked
        static void Look()
        {
            if (looked) return; looked = true; try
            {
                foreach (var m in Harmony.GetAllPatchedMethods()) { var i = Harmony.GetPatchInfo(m); if (i == null) continue; foreach (var p in i.Prefixes.Concat(i.Postfixes).Concat(i.Transpilers).Concat(i.Finalizers)) { if (Optimizations.IsMine(p.owner)) continue; string n = NameOf(p.PatchMethod); if (where.ContainsKey(n) && present.Add(n)) from[n] = p.PatchMethod; } }
                caves = Has("BiomesCore.Patches.WildPlantSpawner_CalculatePlantsWhichCanGrowAt::Prefix"); glitter = Has("ReGrowthCore.Patch_DoCellSteadyEffects::Transpiler"); beds = Has("Hospitality.Patches.ThingFilter_Patch+ThingFilter_Allows_Patch::Prefix"); bodies = Has("ImplantSalvage.StorageSettings_AllowedToAccept_Patch::Postfix");
                vehicleMaps = AccessTools.GetDeclaredMethods(typeof(StoreUtility)).Any(m => m.Name == nameof(StoreUtility.TryFindBestBetterStoreCellFor) && Harmony.GetPatchInfo(m) is { } i && i.Postfixes.Any(p => !Optimizations.IsMine(p.owner)));
                Try("Field Tents", "FieldTents.TentDistrictGroups::Prefix", a => { var t = a.GetType("FieldTents.MapComponent_TentPathing", true); if (AccessTools.PropertyGetter(t, "Any") == null) throw new Exception("no Any"); tents = t; });
                Try("Biomes! Caverns", "BiomesCaverns.Patches.BeautyUtility_CellBeauty_Patch::Transpiler", a => cavern = AccessTools.MethodDelegate<Func<Map, bool>>(AccessTools.Method(a.GetType("BiomesCaverns.Utility", true), "IsCavern", new[] { typeof(Map) })));
                Try("Insectoids", "ThornHive.V13.PersonalCellBeauty::Prefix", a => adapted = AccessTools.StaticFieldRefAccess<bool>(AccessTools.Field(a.GetType("ThornHive.V13.PersonalBeautyContext", true), "Adapted")));
                Try("Vehicle Framework", "SmashTools.CameraController::CameraViewRenderInRect_MapMesh_Runtime", a => { var t = a.GetType("SmashTools.CameraController", true); cameraSees = AccessTools.MethodDelegate<Func<CellRect>>(AccessTools.PropertyGetter(t, "CurrentViewRect")); cameraInUse = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(t, "InUse")); });
                Try("Biomes! Prehistoric", "BiomesPrehistoric.PlantSpawnerPatch::Postfix", a => leaveOut = OneList(from["BiomesPrehistoric.PlantSpawnerPatch::Postfix"]));
            }
            catch (Exception e) { Say("looking for other mods: " + e.Message); }
        }
        static readonly Dictionary<string, MethodInfo> from = new Dictionary<string, MethodInfo>();
        static void Try(string who, string change, Action<Assembly> what) { if (!from.TryGetValue(change, out var m)) return; try { what(m.DeclaringType.Assembly); } catch (Exception e) { Say(who + " is another version than the one this was written for: " + e.Message); } }
        // (whether the other mod takes the list itself or a reference to it)
        delegate void ByRef(ref List<ThingDef> l);
        static Action<List<ThingDef>> OneList(MethodInfo m) { var p = m.GetParameters(); if (p.Length != 1) throw new Exception("takes something else"); if (!p[0].ParameterType.IsByRef) return AccessTools.MethodDelegate<Action<List<ThingDef>>>(m); var f = AccessTools.MethodDelegate<ByRef>(m); return l => f(ref l); }
        static readonly HashSet<string> said = new HashSet<string>(); static void Say(string what) { if (said.Add(what)) Log.Warning("[Gone to Plaid] " + what); }

        // Field Tents: a tent is a room of its own and cuts the area it stands in. On a map with a tent on it rooms are put together by the game, with the tents' own rules
        static Map tentMap; static Func<bool> anyTent;
        public static bool Tents(Map m)
        {
            Look(); if (tents == null || m == null) return false; if (!ReferenceEquals(m, tentMap)) { anyTent = null; var c = m.components?.FirstOrDefault(x => tents.IsInstanceOfType(x)); if (c == null) return false; anyTent = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), c, AccessTools.PropertyGetter(tents, "Any")); tentMap = m; } return anyTent != null && anyTent();
        }
        // Biomes! Caverns and Insectoids: somebody who feels different about what he sees, or a cave that isn't "outdoors"
        public static bool OwnBeauty(Map m) { Look(); return adapted != null && adapted() || cavern != null && cavern(m); }
        // Biomes! Framework: in some biomes the plants of caves are the ordinary ones
        public static bool Caves(Map m, IntVec3 c, bool cave) { Look(); return cave && !(caves && MapGenUtility.BiomeAt(m, c).wildPlantsAreCavePlants); }
        // Biomes! Prehistoric: the player can have only plants of its own, or none of them
        // the same for a whole biome (plants in waves), and which kinds are taken out afterwards
        public static bool Caves(BiomeDef b, bool cave) { Look(); return cave && !(caves && b.wildPlantsAreCavePlants); }
        public static bool[] LeftOut(ThingDef[] l) { Look(); var r = new bool[l.Length]; if (leaveOut == null) return r; var x = l.ToList(); leaveOut(x); var left = new HashSet<ThingDef>(x); for (int i = 0; i < r.Length; i++) r[i] = !left.Contains(l[i]); return r; }
        public static void Grown(List<ThingDef> l) { Look(); leaveOut?.Invoke(l); }
        // Biomes! Framework: chooses the ore by biome and puts it down by itself. Then the rock is put down first (all at once), and the ore afterwards, as in the game
        public static bool OwnOre { get { Look(); return Has("BiomesCore.Patches.GenStep_ScatterLumpsMineable_OrePreferredBiome::Prefix"); } }
        // kinds that are put down one by one, because another mod may change this kind when it comes
        public static bool OneByOne(ThingDef d) => Marked(d, "Fortified.ModExtension_ReplaceBuilding") || d.building != null && (d.building.isWall || d.building.paintable) && Optimizations.OthersPatch(AccessTools.DeclaredMethod(typeof(Building), nameof(Building.SpawnSetup)));
        // things a storage may see differently: beds for guests (Hospitality) and bodies with implants (Implant Salvage). The game is asked about each
        public static bool AskGame(Thing t) { Look(); return bodies && t is Corpse || beds && Bed(t.GetInnerIfMinified().def); }
        public static bool AskGame(ThingDef d) { Look(); return bodies && typeof(Corpse).IsAssignableFrom(d.thingClass) || beds && Bed(d); }
        static byte[] bed; static bool Bed(ThingDef d) { int i = d.index; if (bed == null || i >= bed.Length) Array.Resize(ref bed, Math.Max(DefDatabase<ThingDef>.DefCount, i + 1)); byte b = bed[i]; if (b == 0) bed[i] = b = (byte)(Marked(d, "Hospitality.GuestBedExtension") ? 2 : 1); return b == 2; }
        // Vehicle Map Framework: storage in vehicles standing on the map is looked at after the map's own. (So the search can't be compared with "the game's answer" any more)
        // Vehicle Map Framework: is there a vehicle on this map that is a map of its own (with storage in it)? Those are among the game's maps, so with a single map there is none
        static bool carriersLooked; static Func<Map, bool, HashSet<Map>> carriers; internal static bool Carriers(Map m)
        {
            if (!MoreStorage || Find.Maps.Count <= 1) return false; if (!carriersLooked) { carriersLooked = true; try { var u = AccessTools.TypeByName("VehicleMapFramework.VehicleMapUtility"); var f = u == null ? null : AccessTools.GetDeclaredMethods(u).FirstOrDefault(x => x.Name == "BaseMapAndVehicleMaps" && x.ReturnType == typeof(HashSet<Map>) && x.GetParameters().Length == 2); if (f != null) carriers = AccessTools.MethodDelegate<Func<Map, bool, HashSet<Map>>>(f); } catch { } } return carriers == null || carriers(m, false).Count > 1;
        }
        public static bool MoreStorage { get { Look(); return vehicleMaps; } }
        // Vanilla Furniture Expanded - Factory: what lies on a conveyor rots with it
        public static bool Weathers(ThingDef d) => d.thingClass?.FullName == "VanillaFurnitureExpandedFactory.Building_Conveyor";
        // ReGrowth 2: glitter over cold tiles near the view: those tiles are the game's
        public static bool Glitters(Map m, out CellRect near) { Look(); near = default; if (!glitter || !ReferenceEquals(Current.Game?.CurrentMap, m) || Find.CameraDriver is not { } camera) return false; near = camera.CurrentViewRect.ExpandedBy(64); return true; }
        // Vehicle Framework: its camera can follow a vehicle that takes off, while the player's own view stays where it was
        static Func<bool> cameraInUse; static Func<CellRect> cameraSees;
        public static bool SecondView(out CellRect r) { Look(); if (cameraInUse != null && cameraInUse()) { r = cameraSees(); return true; } r = default; return false; }
        // Vehicle Map Framework: "how many tiles a tick" is asked of a function of its own, which throws a die on the small maps in vehicles (code changes are put in one after the other: this mod may find theirs there already)
        internal static bool CountsTiles(MethodInfo m) => m.IsStatic && m.ReturnType == typeof(int) && NameOf(m) == "VehicleMapFramework.VMF_HarmonyPatches.Patch_SteadyEnvironmentEffects_SteadyEnvironmentEffectsTick::ChanceToInt";
        // The inside of a vehicle is a small map of its own, and drawn by the other mod from its squares. Nothing is gained on small maps, so all of them are drawn the game's way
        public static bool Small(Map m) => m != null && m.Size.x * m.Size.z < 75 * 75;

        // who else hears of each new building or thing (MapEvents)? Known ones that start anew when the map is ready needn't be told while it is made. All others are told of each, after all of them have come
        static readonly HashSet<string> deaf = new HashSet<string> { "Vehicles.BuildingGrid::UpdateBuilding" };
        public static List<Action<T>> Listeners<T>(Action<T> all) { var l = new List<Action<T>>(); if (all != null) foreach (var d in all.GetInvocationList()) if (d.Method.DeclaringType?.Assembly != typeof(Map).Assembly && !deaf.Contains(NameOf(d.Method))) l.Add((Action<T>)d); return l; }
        public static void Tell<T, TThing>(List<Action<T>> who, List<TThing> things, int from, int n) where T : Thing where TThing : Thing
        {
            foreach (var a in who) try { for (int i = 0; i < n; i++) a((T)(Thing)things[from + i]); } catch (Exception e) { Log.Error("[Gone to Plaid] " + NameOf(a.Method) + " was told of new things and failed: " + e); }
        }

        // ---------------- for the settings and the report
        public static void Again() { PathFloors.Again(); looked = toldSeen = false; met.Clear(); present.Clear(); from.Clear(); tents = null; tentMap = null; anyTent = null; cavern = null; adapted = null; leaveOut = null; bed = null; cameraInUse = null; cameraSees = null; }
        public static void Forget() { tentMap = null; anyTent = null; }
        public static string Report()
        {
            var sb = new System.Text.StringBuilder(); lock (gate)
            {
                sb.AppendLine($"  Other mods' changes that were looked at and don't matter where they are ({fine.Count}):"); foreach (var x in fine.OrderBy(x => x)) sb.AppendLine("    " + x); sb.AppendLine($"  Other mods' changes this mod knows nothing about, so the game does this piece itself ({unknown.Count}):"); foreach (var x in unknown.OrderBy(x => x)) sb.AppendLine("    " + x);
            }
            lock (Optimizations.Plain) if (Optimizations.Plain.Count > 0) { sb.AppendLine($"  Functions where any change of another mod counts, and the game does the piece itself ({Optimizations.Plain.Count}):"); foreach (var kv in Optimizations.Plain) sb.AppendLine("    " + kv.Key + ": " + kv.Value); }
            if (Sorting != "") sb.AppendLine("  " + Sorting); return sb.ToString();
        }
        // after a map was made: which changes of other mods kept this mod from doing a piece of it
        internal static string InTheWay() { lock (gate) { var l = unknown.Where(x => x.StartsWith("Plants:") || x.StartsWith("Rocks:") || x.StartsWith("Growing:") || x.StartsWith("Floors:") || x.StartsWith("Gone:") || x.StartsWith("Hives:") || x.StartsWith("Order:") || x.StartsWith("Dirt:")).OrderBy(x => x, StringComparer.Ordinal).ToList(); return l.Count == 0 ? "" : "; left to the game because of other mods: " + string.Join(", ", l); } }
    }
}
