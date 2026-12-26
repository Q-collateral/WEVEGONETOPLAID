using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;

namespace GoneToPlaid.Benchmark
{
    // Builds a big working colony on the benchmark map, in steps, so the parts of the game a fresh crash-landing never
    // exercises (hauling to stockpiles, bills at work benches, beds, meals, research, lights, fires for heat, mining,
    // tree cutting, construction) get measured. Everything is placed from one fixed random sequence, so the same
    // settings give the same colony every time.
    //
    // Per 25 colonists one "set" of 21x21 walled, roofed buildings is added: barracks (beds), a dining and
    // recreation hall, a workshop (cooking, butchering, tailoring, smithing, stonecutting, research, all with bills set
    // to "forever"), two storerooms (stockpile zones and shelves full of items), plus a field, loose items to haul,
    // trees to cut, rock to mine and walls to build.
    public static class ColonyBuilder
    {
        const int B = 21, Gap = 2, Pitch = B + Gap, PerSet = 25;
        enum Kind { Barracks, Dining, Workshop, Storage, Field }
        static readonly Kind[] SetKinds = { Kind.Barracks, Kind.Dining, Kind.Workshop, Kind.Storage, Kind.Storage, Kind.Field };

        internal static List<CellRect> slots;
        internal static int nextSlot, sets;
        internal static readonly List<CellRect> used = new List<CellRect>();
        internal static readonly List<CellRect> living = new List<CellRect>();
        internal static IntVec3 center;
        public static int things, items, zones, bills, designations, blueprints;
        public static string lastProblem = "";

        public static bool Active;   // the storyteller is quiet while this is set
        public static bool Lively;   // the colony grows with the storyteller, fights, fires and breakdowns going on as usual (the night run)

        public static void Reset()
        {
            slots = null; nextSlot = 0; sets = 0; used.Clear(); living.Clear();
            things = items = zones = bills = designations = blueprints = 0; lastProblem = "";
        }

        static ThingDef D(string name) => DefDatabase<ThingDef>.GetNamedSilentFail(name);

        public static int Colonists(Map map) => map.mapPawns.FreeColonistsSpawnedCount;
        // the colony's middle (where its buildings spread out from), and the rooms placed so far (for other tests)
        public static IntVec3 Center(Map map) => slots != null ? center : (MapGenerator.PlayerStartSpotValid ? MapGenerator.PlayerStartSpot : map.Center);
        public static List<CellRect> Occupied() => new List<CellRect>(used);

        // Adds sets of buildings and colonists until the colony has `target` colonists.
        public static void GrowTo(Map map, int target, int seed)
        {
            if (!Lively) { Active = true; CalmNow(map); }
            Rand.PushState(seed);
            try
            {
                if (slots == null) PlanSlots(map);
                int setsNeeded = (target + PerSet - 1) / PerSet;
                while (sets < setsNeeded)
                {
                    if (!AddSet(map)) { lastProblem = "no more room for buildings on this map (" + sets + " sets)"; break; }
                    sets++;
                }
                int have = Colonists(map);
                for (int i = have; i < target; i++) AddColonist(map);
                StartResearch();
            }
            finally { Rand.PopState(); }
        }

        // ---------------------------------------------------------------- layout
        internal static void PlanSlots(Map map)
        {
            center = MapGenerator.PlayerStartSpotValid ? MapGenerator.PlayerStartSpot : map.Center;
            slots = new List<CellRect>();
            var inner = CellRect.WholeMap(map).ContractedBy(8);
            for (int r = 0; r < 40 && slots.Count < 400; r++)
                for (int i = -r; i <= r; i++)
                    for (int j = -r; j <= r; j++)
                    {
                        if (Math.Max(Math.Abs(i), Math.Abs(j)) != r) continue;
                        var rect = new CellRect(center.x + i * Pitch - B / 2, center.z + j * Pitch - B / 2, B, B);
                        if (!inner.Contains(rect.Min) || !inner.Contains(rect.Max)) continue;
                        if (Usable(map, rect)) slots.Add(rect);
                    }
        }

        static bool Usable(Map map, CellRect rect)
        {
            foreach (var c in rect.ExpandedBy(1))
            {
                if (!c.InBounds(map)) return false;
                var t = c.GetTerrain(map);
                if (t == null || t.IsWater || t.passability == Traversability.Impassable) return false;
            }
            return true;
        }

        static bool AddSet(Map map)
        {
            if (nextSlot + SetKinds.Length > slots.Count) return false;
            foreach (var kind in SetKinds)
            {
                var rect = slots[nextSlot++];
                Clear(map, rect.ExpandedBy(1));
                used.Add(rect);
                switch (kind)
                {
                    case Kind.Barracks: Room(map, rect); Barracks(map, rect); living.Add(rect); break;
                    case Kind.Dining: Room(map, rect); Dining(map, rect); living.Add(rect); break;
                    case Kind.Workshop: Room(map, rect); Workshop(map, rect); break;
                    case Kind.Storage: Room(map, rect); Storage(map, rect); break;
                    case Kind.Field: Field(map, rect); break;
                }
            }
            LooseItems(map, 120);
            Designate(map, 60, 60);
            Blueprints(map, 24);
            return true;
        }

        // the next room of the plan, as a player would place it: blueprints for walls, doors and furniture, zones at once; the colonists fetch the material and build it
        static bool planning;
        internal static bool PlanRoom(Map map)
        {
            if (slots == null) PlanSlots(map); if (nextSlot >= slots.Count) return false; var rect = slots[nextSlot]; var kind = SetKinds[nextSlot % SetKinds.Length]; nextSlot++; used.Add(rect); planning = true;
            try
            {
                foreach (var c in rect) { if (!c.InBounds(map)) continue; if (c.GetFirstMineable(map) != null && map.designationManager.DesignationAt(c, DesignationDefOf.Mine) == null) { map.designationManager.AddDesignation(new Designation(c, DesignationDefOf.Mine, null)); designations++; } }
                switch (kind) { case Kind.Barracks: Room(map, rect); Barracks(map, rect); living.Add(rect); break; case Kind.Dining: Room(map, rect); Dining(map, rect); living.Add(rect); break; case Kind.Workshop: Room(map, rect); Workshop(map, rect); break; case Kind.Storage: Room(map, rect); Storage(map, rect); break; case Kind.Field: Field(map, rect); break; }
            }
            finally { planning = false; }
            return true;
        }

        static void Clear(Map map, CellRect rect)
        {
            var tmp = new List<Thing>();
            foreach (var c in rect)
            {
                if (!c.InBounds(map)) continue;
                tmp.Clear(); tmp.AddRange(c.GetThingList(map));
                foreach (var t in tmp) if (!(t is Pawn) && !t.Destroyed && t.def.destroyable) t.Destroy(DestroyMode.Vanish);
                if (map.roofGrid.Roofed(c)) map.roofGrid.SetRoof(c, null);
                foreach (var d in map.designationManager.AllDesignationsAt(c).ToList()) map.designationManager.RemoveDesignation(d);
            }
        }

        static Thing Place(Map map, ThingDef def, IntVec3 c, Rot4 rot, ThingDef stuff = null)
        {
            if (def == null) return null;
            try
            {
                if (def.MadeFromStuff && stuff == null) stuff = GenStuff.DefaultStuffFor(def);
                if (planning) { if (!def.BuildableByPlayer || c.GetFirstBuilding(map) != null && !c.GetFirstBuilding(map).def.mineable) return null; blueprints++; return GenConstruct.PlaceBlueprintForBuild(def, c, map, rot, Faction.OfPlayer, def.MadeFromStuff ? stuff : null, null, null, true); }
                var t = ThingMaker.MakeThing(def, def.MadeFromStuff ? stuff : null);
                if (t.def.CanHaveFaction) t.SetFactionDirect(Faction.OfPlayer);
                var s = GenSpawn.Spawn(t, c, map, rot, WipeMode.Vanish);
                things++;
                return s;
            }
            catch (Exception e) { lastProblem = def.defName + ": " + e.Message; return null; }
        }

        static void Room(Map map, CellRect rect)
        {
            var wall = ThingDefOf.Wall; var door = ThingDefOf.Door; var steel = ThingDefOf.Steel;
            var doors = new HashSet<IntVec3> {
                new IntVec3(rect.CenterCell.x, 0, rect.minZ), new IntVec3(rect.CenterCell.x, 0, rect.maxZ),
                new IntVec3(rect.minX, 0, rect.CenterCell.z), new IntVec3(rect.maxX, 0, rect.CenterCell.z) };
            foreach (var c in rect.EdgeCells) Place(map, doors.Contains(c) ? door : wall, c, Rot4.North, steel);
            if (!planning) foreach (var c in rect.ContractedBy(1)) map.roofGrid.SetRoof(c, RoofDefOf.RoofConstructed);
        }

        // Places a building at the first spot (rows from the far wall, then columns) where it and its work spot fit,
        // keeping one free row in front of each piece and the door paths clear.
        sealed class Layout
        {
            public readonly CellRect inner; public readonly HashSet<IntVec3> taken = new HashSet<IntVec3>();
            public Layout(CellRect room)
            {
                inner = room.ContractedBy(1);
                // the cross through the doors stays free
                foreach (var c in inner) if (c.x == room.CenterCell.x || c.z == room.CenterCell.z) taken.Add(c);
            }
            public bool Fits(Map map, ThingDef def, IntVec3 at, Rot4 rot)
            {
                foreach (var c in GenAdj.OccupiedRect(at, rot, def.Size)) if (!inner.Contains(c) || taken.Contains(c)) return false;
                if (def.hasInteractionCell)
                {
                    var ic = ThingUtility.InteractionCellWhenAt(def, at, rot, map);
                    if (!inner.Contains(ic) || taken.Contains(ic)) return false;
                }
                return true;
            }
            public void Take(Map map, ThingDef def, IntVec3 at, Rot4 rot)
            {
                foreach (var c in GenAdj.OccupiedRect(at, rot, def.Size)) taken.Add(c);
                if (def.hasInteractionCell) taken.Add(ThingUtility.InteractionCellWhenAt(def, at, rot, map));
            }
            public Thing Put(Map map, ThingDef def, Rot4 rot, ThingDef stuff = null)
            {
                if (def == null) return null;
                for (int z = inner.maxZ; z >= inner.minZ; z--)
                    for (int x = inner.minX; x <= inner.maxX; x++)
                    {
                        var at = new IntVec3(x, 0, z);
                        if (!Fits(map, def, at, rot)) continue;
                        Take(map, def, at, rot);
                        return Place(map, def, at, rot, stuff);
                    }
                return null;
            }
        }

        static void Lights(Map map, Layout l, int torches)
        {
            var torch = D("TorchLamp"); var fire = D("Campfire");
            var corners = new[] { new IntVec3(l.inner.minX, 0, l.inner.minZ), new IntVec3(l.inner.maxX, 0, l.inner.minZ), new IntVec3(l.inner.minX, 0, l.inner.maxZ), new IntVec3(l.inner.maxX, 0, l.inner.maxZ) };
            for (int i = 0; i < Math.Min(torches, 4); i++) if (l.Fits(map, torch, corners[i], Rot4.North)) { l.Take(map, torch, corners[i], Rot4.North); Fuel(Place(map, torch, corners[i], Rot4.North)); }
            Fuel(l.Put(map, fire, Rot4.North));
        }

        static void Fuel(Thing t)
        {
            var f = t?.TryGetComp<CompRefuelable>();
            if (f != null) f.Refuel(f.Props.fuelCapacity);
        }

        static void Barracks(Map map, CellRect rect)
        {
            var l = new Layout(rect);
            Lights(map, l, 4);
            var bed = ThingDefOf.Bed; var wood = ThingDefOf.WoodLog;
            for (int i = 0; i < PerSet + 3; i++) if (l.Put(map, bed, Rot4.South, wood) == null) break;
        }

        static void Dining(Map map, CellRect rect)
        {
            var l = new Layout(rect);
            Lights(map, l, 4);
            var table = D("Table2x2c"); var chair = D("DiningChair"); var wood = ThingDefOf.WoodLog;
            for (int i = 0; i < 6; i++)
            {
                var t = l.Put(map, table, Rot4.North, wood);
                if (t == null) break;
                var r = t.OccupiedRect();
                foreach (var (c, rot) in new[] { (new IntVec3(r.minX - 1, 0, r.minZ), Rot4.East), (new IntVec3(r.minX - 1, 0, r.maxZ), Rot4.East), (new IntVec3(r.maxX + 1, 0, r.minZ), Rot4.West), (new IntVec3(r.maxX + 1, 0, r.maxZ), Rot4.West) })
                    if (l.Fits(map, chair, c, rot)) { l.Take(map, chair, c, rot); Place(map, chair, c, rot, wood); }
            }
            l.Put(map, D("HorseshoesPin"), Rot4.North);
            l.Put(map, D("HorseshoesPin"), Rot4.North);
            l.Put(map, D("ChessTable"), Rot4.North, wood);
        }

        static void Workshop(Map map, CellRect rect)
        {
            var l = new Layout(rect);
            Lights(map, l, 4);
            foreach (var name in new[] { "FueledStove", "FueledStove", "TableButcher", "HandTailoringBench", "FueledSmithy", "TableStonecutter", "SimpleResearchBench", "SimpleResearchBench", "CraftingSpot" })
            {
                var t = l.Put(map, D(name), Rot4.South);
                Fuel(t);
                if (t is Building_WorkTable wt) AddBills(wt);
            }
        }

        internal static void AddBills(Building_WorkTable wt)
        {
            int n = 0;
            foreach (var r in wt.def.AllRecipes)
            {
                if (n >= 3) break;
                if (r == null || !r.AvailableNow || r.products == null || r.products.Count == 0) continue;
                try
                {
                    var b = r.MakeNewBill();
                    if (b is Bill_Production bp) bp.repeatMode = BillRepeatModeDefOf.Forever;
                    wt.BillStack.AddBill(b);
                    n++; bills++;
                }
                catch { }
            }
        }

        static readonly string[] Goods = { "Steel", "WoodLog", "Cloth", "ComponentIndustrial", "Silver", "BlocksGranite", "MedicineHerbal", "MedicineIndustrial",
            "MealSurvivalPack", "MealSurvivalPack", "MealSurvivalPack", "RawPotatoes", "RawRice", "Leather_Plain", "Plasteel", "Gold", "Uranium", "Jade",
            "Apparel_Parka", "Apparel_BasicShirt", "Apparel_Pants", "MeleeWeapon_Knife", "Gun_Revolver", "Beer", "Chemfuel", "Hay", "Kibble", "Pemmican" };

        static void Storage(Map map, CellRect rect)
        {
            var l = new Layout(rect);
            Lights(map, l, 2);
            var shelf = D("Shelf"); var wood = ThingDefOf.WoodLog;
            for (int i = 0; i < 8; i++) if (l.Put(map, shelf, Rot4.South, wood) == null) break;
            var zone = new Zone_Stockpile(StorageSettingsPreset.DefaultStockpile, map.zoneManager);
            map.zoneManager.RegisterZone(zone);
            zones++;
            foreach (var c in l.inner) if (c.GetEdifice(map) == null && map.zoneManager.ZoneAt(c) == null && !c.GetThingList(map).Any(t => !t.def.CanOverlapZones || t.def.entityDefToBuild is ThingDef d && !d.CanOverlapZones)) zone.AddCell(c); if (planning) return;   // shelves are storage of their own; a zone can't cover them
            var goods = Goods.Select(D).Where(d => d != null).ToList();
            foreach (var c in l.inner)
            {
                if (Rand.Value < 0.15f) continue;
                var ed = c.GetEdifice(map);
                if (ed != null && !(ed is Building_Storage)) continue;
                int stacks = ed is Building_Storage ? 3 : 1;
                for (int k = 0; k < stacks; k++) Item(map, goods.RandomElement(), c);
            }
        }

        static void Item(Map map, ThingDef def, IntVec3 c)
        {
            if (def == null) return;
            try
            {
                var t = ThingMaker.MakeThing(def, def.MadeFromStuff ? GenStuff.DefaultStuffFor(def) : null);
                t.stackCount = Math.Max(1, def.stackLimit);
                GenSpawn.Spawn(t, c, map, Rot4.North, WipeMode.Vanish);
                items++; things++;
            }
            catch (Exception e) { lastProblem = def.defName + ": " + e.Message; }
        }

        static void Field(Map map, CellRect rect)
        {
            var zone = new Zone_Growing(map.zoneManager);
            map.zoneManager.RegisterZone(zone);
            zones++;
            var potato = D("Plant_Potato") ?? D("Plant_Rice");
            if (potato != null) zone.SetPlantDefToGrow(potato);
            foreach (var c in rect) if (c.GetTerrain(map).fertility > 0.5f && c.GetEdifice(map) == null && map.zoneManager.ZoneAt(c) == null && !c.GetThingList(map).Any(t => !t.def.CanOverlapZones)) zone.AddCell(c);
        }

        static void LooseItems(Map map, int count)
        {
            var defs = new[] { "WoodLog", "Steel", "BlocksGranite", "Cloth", "ChunkGranite" }.Select(D).Where(d => d != null).ToList();
            int placed = 0, tries = 0;
            int radius = (int)Math.Sqrt(used.Count) * Pitch / 2 + Pitch;
            while (placed < count && tries++ < count * 20)
            {
                var c = center + new IntVec3(Rand.RangeInclusive(-radius, radius), 0, Rand.RangeInclusive(-radius, radius));
                if (!c.InBounds(map) || !c.Standable(map) || InUsed(c) || c.GetFirstItem(map) != null) continue;
                Item(map, defs.RandomElement(), c);
                placed++;
            }
        }

        static bool InUsed(IntVec3 c) { foreach (var r in used) if (r.ExpandedBy(1).Contains(c)) return true; return false; }

        internal static void Designate(Map map, int mine, int cut)
        {
            int radius = (int)Math.Sqrt(used.Count) * Pitch / 2 + Pitch * 2;
            var dm = map.designationManager;
            int m = 0, k = 0;
            foreach (var c in GenRadial.RadialCellsAround(center, Math.Min(radius, 56), true))
            {
                if (!c.InBounds(map) || InUsed(c)) continue;
                if (m < mine && c.GetFirstMineable(map) != null && dm.DesignationAt(c, DesignationDefOf.Mine) == null)
                { dm.AddDesignation(new Designation(c, DesignationDefOf.Mine, null)); m++; designations++; }
                if (k < cut)
                {
                    var p = c.GetPlant(map);
                    if (p != null && p.def.plant.IsTree && dm.DesignationOn(p, DesignationDefOf.CutPlant) == null)
                    { dm.AddDesignation(new Designation(p, DesignationDefOf.CutPlant, null)); k++; designations++; }
                }
                if (m >= mine && k >= cut) break;
            }
        }

        static void Blueprints(Map map, int count)
        {
            if (used.Count == 0) return;
            var rect = used[used.Count - 1].ExpandedBy(Gap);
            int n = 0;
            foreach (var c in rect.EdgeCells)
            {
                if (n >= count) break;
                if (!c.InBounds(map) || !c.Standable(map) || c.GetFirstBuilding(map) != null) continue;
                try { GenConstruct.PlaceBlueprintForBuild(ThingDefOf.Wall, c, map, Rot4.North, Faction.OfPlayer, ThingDefOf.WoodLog, null, null, true); n++; blueprints++; }
                catch { }
            }
        }

        internal static void AddColonist(Map map)
        {
            try
            {
                var req = new PawnGenerationRequest(PawnKindDefOf.Colonist, Faction.OfPlayer, PawnGenerationContext.NonPlayer, forceGenerateNewPawn: true, developmentalStages: DevelopmentalStage.Adult);
                var p = PawnGenerator.GeneratePawn(req);
                var room = living.Count > 0 ? living[Rand.Range(0, living.Count)] : CellRect.CenteredOn(center, 5);
                IntVec3 c = room.ContractedBy(1).RandomCell;
                for (int i = 0; i < 30 && !c.Standable(map); i++) c = room.ContractedBy(1).RandomCell;
                if (!c.Standable(map)) CellFinder.TryFindRandomCellNear(center, map, 20, x => x.Standable(map), out c);
                GenSpawn.Spawn(p, c, map);
            }
            catch (Exception e) { lastProblem = "colonist: " + e.Message; }
        }

        internal static void StartResearch()
        {
            try
            {
                var rm = Find.ResearchManager;
                var p = DefDatabase<ResearchProjectDef>.AllDefsListForReading.FirstOrDefault(r => !r.IsFinished && r.CanStartNow);
                if (p != null) rm.SetCurrentProject(p);
            }
            catch { }
        }

        public static string Describe(Map map) =>
            $"{Colonists(map)} colonists, {sets} sets of buildings, {things:N0} placed, {items:N0} item stacks, {zones} zones, {bills} bills, {designations} designations, {blueprints} blueprints"
            + (lastProblem.Length > 0 ? " (last problem: " + lastProblem + ")" : "");

        // what the colonists are doing, for the report
        public static string Jobs(Map map)
        {
            var counts = new Dictionary<string, int>();
            foreach (var p in map.mapPawns.FreeColonistsSpawned)
            {
                string j = p.CurJobDef?.defName ?? "none";
                counts.TryGetValue(j, out int n); counts[j] = n + 1;
            }
            return string.Join(", ", counts.OrderByDescending(k => k.Value).Take(10).Select(k => k.Key + " " + k.Value));
        }

        [HarmonyPatch(typeof(Storyteller), nameof(Storyteller.StorytellerTick))]
        static class Patch_QuietStoryteller { static bool Prefix() => !Active; }

        // Calm colony while the test runs, so runs can be compared: clear weather (no lightning), no fires starting,
        // no social fights and no mental breaks. Only while the colony test is running; normal games are untouched.
        public static long calmFires, calmFights, calmBreaks;
        [HarmonyPatch(typeof(WeatherDecider), "ChooseNextWeather")]
        static class Patch_CalmWeather { static bool Prefix(ref WeatherDef __result) { if (!Active) return true; __result = WeatherDefOf.Clear; return false; } }
        [HarmonyPatch(typeof(FireUtility), nameof(FireUtility.TryStartFireIn))]
        static class Patch_CalmFire { static bool Prefix(ref bool __result) { if (!Active || FireTest.AllowFire) return true; calmFires++; __result = false; return false; } }
        [HarmonyPatch(typeof(FireUtility), nameof(FireUtility.TryAttachFire))]
        static class Patch_CalmAttachedFire { static bool Prefix() { if (!Active || FireTest.AllowFire) return true; calmFires++; return false; } }
        [HarmonyPatch(typeof(Pawn_InteractionsTracker), nameof(Pawn_InteractionsTracker.StartSocialFight))]
        static class Patch_CalmFights { static bool Prefix() { if (!Active) return true; calmFights++; return false; } }
        [HarmonyPatch(typeof(MentalStateHandler), nameof(MentalStateHandler.TryStartMentalState))]
        static class Patch_CalmBreaks { static bool Prefix(ref bool __result) { if (!Active) return true; calmBreaks++; __result = false; return false; } }

        // set the weather clear at once when the colony test begins (the weather decider only picks the next one)
        internal static void CalmNow(Map map)
        {
            try { if (map?.weatherManager != null && map.weatherManager.curWeather != WeatherDefOf.Clear) map.weatherManager.TransitionTo(WeatherDefOf.Clear); } catch { }
        }
    }
}
