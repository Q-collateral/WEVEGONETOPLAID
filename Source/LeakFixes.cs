using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI;
using Verse.AI.Group;
using Verse.Profile;

namespace GoneToPlaid
{
    // ------------------------------------------------------------------------------------------------------------
    // Leaving a game (back to the main menu, or loading another save) leaves the old game in memory: a heap snapshot
    // at the main menu after 22 games held 18 old maps, 2.9 million plants and 14,000 pawns (2.5 GB), with the base
    // game alone. Everything was held by the game's own static caches and scratch lists, none of which are emptied
    // when a game ends:
    //  - the meditation-focus cache keeps every pawn it was ever asked about (only the dead ones are removed), and
    //    through them every map they were on;
    //  - the "take to pen" and "rebalance animals in pens" work givers keep a pen calculator for every map they saw;
    //  - gravship and slave-rebellion lookups keyed by map;
    //  - scratch lists (signal receivers, designations, gathering spots, explosion targets, shooting targets,
    //    flammable things, world objects) keep whatever they held last, which can be a whole map's things;
    //  - the cached Anomaly component and the stat caches hold the last game until a new one starts;
    //  - the pawn finder's result lists hold the last answer.
    //
    // When a game ends, these are emptied here. None of them is ever asked about an old game's objects again (the
    // keys are the old pawns, maps and things themselves, and scratch lists are always filled afresh before use), so
    // nothing the game does changes; only the old game can now be collected. When a single map goes away during
    // play, its entries are taken out of the caches keyed by map, and a pawn discarded by the world is taken out of
    // the meditation cache.
    public static class LeakFixes
    {
        public static int fieldsKnown, fieldsSwept; public static long games, entries, mapsDropped, pawnsDropped;
        static List<FieldInfo> fields;
        static readonly Dictionary<Type, MethodInfo> clearOf = new Dictionary<Type, MethodInfo>();
        const BindingFlags SF = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        static readonly FieldInfo siege = AccessTools.Field(typeof(SiegeBlueprintPlacer), "faction");
        static readonly (string type, string field)[] Known =
        {
            ("Verse.GizmoGridDrawer", "objList"),      // the buttons of who was selected last
                        ("Verse.AI.WanderUtility", "candidateBuildingsInRandomOrder"),      // (emptied by the game itself before each use; kept a whole 7000 x 7000 map, and two of 16 in round 50)
("RimWorld.MeditationFocusTypeAvailabilityCache", "pawnCanUseMeditationTypeCached"),
            ("RimWorld.GravshipUtility", "tmpMapToGravship"),
            ("RimWorld.SlaveRebellionUtility", "cachedCombinedSlaveRebellionMTB"),
            ("RimWorld.SignalManager", "tmpReceivers"),
            ("RimWorld.JoyGiver_SocialRelax", "workingSpots"),
            ("Verse.DesignationManager", "tmpDesignations"),
            ("RimWorld.Alert_NeedMiner", "tmpDesignations"),
            ("RimWorld.MineAIUtility", "tmpDesignations"),
            ("RimWorld.Planet.ExpandableWorldObjectsUtility", "tmpWorldObjects"),
            ("RimWorld.Planet.WorldObjectsHolder", "tmpWorldObjects"),
            ("Verse.DamageWorker", "thingsToAffect"),
            ("Verse.AI.AttackTargetFinder", "availableShootingTargets"),
            ("RimWorld.Fire", "flammableList"),
            // found by the round-7 heap snapshot (each kept old games alive after being played in)
            ("RimWorld.FoodUtility", "ideoIngestThoughtsCache"),          // keyed by the old game's ideoligions: 3.6 GB
            ("RimWorld.JobGiver_FireStartingSpree", "potentialTargets"),
            ("RimWorld.JobGiver_AICastAnimalWarcall", "potentialTargets"),
            ("Verse.AI.MentalState_InsultingSpreeAll", "candidates"),
            ("Verse.AI.MentalState_TargetedInsultingSpree", "candidates"),
            ("Verse.AI.MentalState_TantrumRandom", "candidates"),
            ("RimWorld.JobDriver_TendPatient", "tmpCollectToils"),
            ("Verse.GenPlace", "thingList"),
            ("Verse.GenPlace", "cellThings"),
            ("Verse.GenUI", "cellThings"),
            ("Verse.StartingPawnUtility", "StartingAndOptionalPawnGenerationRequests"),   // the game clears it itself when a new colony is set up
            // found by the round-8 heap snapshot (each kept a whole old map alive at the main menu)
            ("Verse.VerbUtility", "cellThingsFiltered"),
            ("RimWorld.WorkGiver_ConstructDeliverResources", "resourcesAvailable"),
            ("RimWorld.LovePartnerRelationUtility", "tmpExistingLovePartners"),
            ("Verse.GenTemperature", "beqRooms"),
        };

        // a type that belongs to one game: things, maps, designations, lords, hediffs, world objects, factions...
        static bool GameType(Type t, int depth = 0)
        {
            if (t == null || depth > 3) return false;
            if (t.IsGenericType) return t.GetGenericArguments().Any(a => GameType(a, depth + 1));
            if (typeof(Def).IsAssignableFrom(t)) return false;
            return typeof(Thing).IsAssignableFrom(t) || typeof(Map).IsAssignableFrom(t) || typeof(Designation).IsAssignableFrom(t)
                || typeof(Lord).IsAssignableFrom(t) || typeof(Hediff).IsAssignableFrom(t) || typeof(WorldObject).IsAssignableFrom(t)
                || typeof(Faction).IsAssignableFrom(t) || typeof(Ideo).IsAssignableFrom(t) || typeof(Job).IsAssignableFrom(t)
                || typeof(ThingComp).IsAssignableFrom(t) || typeof(Zone).IsAssignableFrom(t) || typeof(Area).IsAssignableFrom(t)
                || typeof(Region).IsAssignableFrom(t) || typeof(District).IsAssignableFrom(t) || typeof(Room).IsAssignableFrom(t)
                || typeof(Toil).IsAssignableFrom(t) || typeof(JobDriver).IsAssignableFrom(t) || typeof(LordToil).IsAssignableFrom(t)
                || typeof(Precept).IsAssignableFrom(t) || typeof(Quest).IsAssignableFrom(t) || typeof(Thought).IsAssignableFrom(t)
                || typeof(ISignalReceiver).IsAssignableFrom(t) || typeof(IAttackTarget).IsAssignableFrom(t) || typeof(IThingHolder).IsAssignableFrom(t)
                || t == typeof(LocalTargetInfo) || t == typeof(TargetInfo) || t == typeof(GlobalTargetInfo);
        }

        // a scratch list may hold anything of the game's own (relations, needs, log entries ...), and through it a whole old map: every kind counts but defs and plain numbers
        static bool Loose(Type t, int depth = 0) => t != null && depth <= 3 && (t.IsGenericType ? t.GetGenericArguments().Any(x => Loose(x, depth + 1)) : t.IsArray ? Loose(t.GetElementType(), depth + 1) : t.Assembly == typeof(Thing).Assembly && !t.IsEnum && !typeof(Def).IsAssignableFrom(t) && !typeof(Delegate).IsAssignableFrom(t));

        static bool Collection(Type t) =>
            t.IsGenericType && (t.GetGenericTypeDefinition() == typeof(List<>) || t.GetGenericTypeDefinition() == typeof(HashSet<>)
                || t.GetGenericTypeDefinition() == typeof(Dictionary<,>) || t.GetGenericTypeDefinition() == typeof(Queue<>)
                || t.GetGenericTypeDefinition() == typeof(Stack<>) || t.GetGenericTypeDefinition() == typeof(SortedList<,>));

        // every other static collection of one game's objects (any name): not emptied, only counted after a game
        // ends, so a new holder shows up in the report without a heap snapshot
        static readonly List<FieldInfo> watched = new List<FieldInfo>();
        public static string stillHeld = "";

        static void Resolve()
        {
            if (fields != null) return;
            fields = new List<FieldInfo>();
            var seen = new HashSet<FieldInfo>();
            foreach (var (tn, fn) in Known)
            {
                var f = Named.Type(tn)?.GetField(fn, SF);
                try { if (f != null && !f.IsLiteral && Collection(f.FieldType) && seen.Add(f)) { fields.Add(f); fieldsKnown++; } } catch { }
            }
            // the same kind of scratch list anywhere else in the game: static, named as scratch, holding one game's objects
            foreach (var t in AccessTools.GetTypesFromAssembly(typeof(Thing).Assembly))
            {
                if (t.ContainsGenericParameters) continue;
                FieldInfo[] fs; try { fs = t.GetFields(SF); } catch { continue; }
                foreach (var f in fs)
                {
                    try { if (f.IsLiteral || !Collection(f.FieldType) || !GameType(f.FieldType) && !Loose(f.FieldType)) continue; } catch { continue; }
                    string n = f.Name.TrimStart('_');
                    bool scratch = n.StartsWith("tmp", StringComparison.OrdinalIgnoreCase) || n.StartsWith("temp", StringComparison.OrdinalIgnoreCase)
                        || n.StartsWith("working", StringComparison.OrdinalIgnoreCase) || (t == typeof(PawnsFinder) && n.EndsWith("_Result"));
                    if (scratch && seen.Add(f)) { fields.Add(f); fieldsSwept++; }
                    else if (!scratch && !seen.Contains(f) && GameType(f.FieldType)) watched.Add(f);
                }
            }
        }

        static void Empty(object v)
        {
            if (v == null) return;
            switch (v)
            {
                case IDictionary d: entries += d.Count; d.Clear(); return;
                case IList l: entries += l.Count; l.Clear(); return;
                case ICollection c: entries += c.Count; break;
            }
            var t = v.GetType();
            if (!clearOf.TryGetValue(t, out var m)) clearOf[t] = m = AccessTools.Method(t, "Clear", Type.EmptyTypes);
            m?.Invoke(v, null);
        }

        static readonly AccessTools.FieldRef<StatDef, StatWorker> statWorkerOf = AccessTools.FieldRefAccess<StatDef, StatWorker>("workerInt");
        static readonly AccessTools.FieldRef<WorkGiverDef, WorkGiver> workGiverOf = AccessTools.FieldRefAccess<WorkGiverDef, WorkGiver>("workerInt");
        static readonly AccessTools.FieldRef<WorkGiver_TakeToPen, Dictionary<Map, AnimalPenBalanceCalculator>> pensOf = AccessTools.FieldRefAccess<WorkGiver_TakeToPen, Dictionary<Map, AnimalPenBalanceCalculator>>("balanceCalculatorsCached");
        static readonly AccessTools.FieldRef<WorkGiver_TakeToPen, Pawn> pensPawnOf = AccessTools.FieldRefAccess<WorkGiver_TakeToPen, Pawn>("balanceCalculatorsCachedForPawn");
        static readonly MethodInfo findClear = AccessTools.Method(typeof(Find), "ClearCache");

        // a game has ended: let go of everything of it the game's statics still hold
        // and once more when the main menu has been there for a moment: the last pictures of the old game (portraits, lists under the mouse) are taken after it ended
        static int again; internal static void AtMenu() { if (again > 0 && Current.ProgramState == ProgramState.Entry && Current.Game == null && !LongEventHandler.AnyEventNowOrWaiting && --again == 0 && !keep) { try { ForgetGame(); ForgetOldGames.ForgetAll(); } catch { } OldMaps.GiveBack(); } }
        public static void ForgetGame()
        { EmptyTiles.Forget(); TileNumbers.Forget(); try { Floors.Forget(); PathMemory.LetGo(); } catch { } MapPieces.Forget(); FarSounds.Forget(); BodiesCarried.Forget(); WhoRemembers.Forget(); LeaveInTurns.Forget(); PeopleKnown.Forget(); ReuseKnown.Forget(); PawnsListed.Forget();
            PeopleList.Forget(); MapChanges.Forget(); OpenRoofNumbers.Forget(); FireMarks.Forget(); RegionItems.Forget(); StyleTiles.Forget(); RestingParts.Forget(); PawnTick.Forget(); Ahead.Forget(); IdleTurns.Forget(); Pockets.Forget(); SaveThings.Forget(); LessRubbish.Forget(); RegionDanger.Forget(); CarriedThings.Forget(); FleeFrom.End(); Wealth.Forget(); PlayWindow.End(); IngredientKinds.Forget(); DoorGraph.Forget(); StorageBits.Forget(); KeptLookups.Forget(); Mine(); LoaderRoom();
            Resolve();
            games++;
            foreach (var f in fields) { try { Empty(f.GetValue(null)); } catch { } }
            try { findClear?.Invoke(null, null); } catch { }                       // the cached Anomaly component
            try
            {
                StatCacheFixes.EmptyBig("a game ended"); foreach (var d in DefDatabase<StatDef>.AllDefsListForReading) { var w = statWorkerOf(d); if (w != null) w.TryClearCache(); }
            }
            catch { }
            try
            {
                foreach (var d in DefDatabase<WorkGiverDef>.AllDefsListForReading)
                    if (workGiverOf(d) is WorkGiver_TakeToPen w) { var c = pensOf(w); if (c != null) { entries += c.Count; c.Clear(); } pensPawnOf(w) = null; }
            }
            catch { }
            // pooled toils keep their last pawn (and through it the old map)
            try { if (toilPool?.GetValue(null) is System.Collections.ICollection q && q.Count > 0) { entries += q.Count; Empty(q); } } catch { }
            // quest scripts are defs; a few of their nodes keep the map they last ran for in a field
            try { ForgetQuestNodes(); } catch { }
            // the planet layer under the mouse, kept for the next frame's lookup: the old world's whole surface (260 MB)
            try { if (worldLayer?.GetValue(null) != null) { worldLayer.SetValue(null, null); entries++; } } catch { }
            // who laid siege last (set anew before every siege): its leader stood on the old map, and 10.8 GB of a 7000 x 7000 map stayed at the main menu after a raid (night run of 26 December)
            try { if (siege?.GetValue(null) != null) { siege.SetValue(null, null); entries++; } } catch { }
            // the portraits, with the people they show
            try { PortraitsCache.Clear(); } catch { }
            // what is still held anywhere else
            try
            {
                var held = new List<(string, int)>();
                foreach (var f in watched)
                {
                    object v; try { v = f.GetValue(null); } catch { continue; }
                    int n = v is System.Collections.ICollection c ? c.Count : 0;
                    if (n > 0) held.Add((f.DeclaringType.Name + "." + f.Name, n));
                }
                stillHeld = held.Count == 0 ? "none" : string.Join(", ", held.OrderByDescending(h => h.Item2).Take(12).Select(h => $"{h.Item1} ({h.Item2})")) + (held.Count > 12 ? $" and {held.Count - 12} more" : "");
            }
            catch (Exception e) { stillHeld = "check failed: " + e.Message; }
        }

        // What the loader used to find things by their IDs is emptied after every load but keeps its size: 50-60 MB for a big save, for as long as the game runs.
        public static void LoaderRoom()
        {
            try { if (Scribe.mode != LoadSaveMode.Inactive) return; var l = Scribe.loader; if (l == null) return; var c = l.crossRefs; if (c != null) { Small(c.loadedObjectDirectory?.allObjectsByLoadID); Small(c.loadedObjectDirectory?.allThingsByThingID); Small(c.loadIDs?.idsRead); Small(c.loadIDs?.idListsRead); if (c.crossReferencingExposables != null && c.crossReferencingExposables.Count == 0) c.crossReferencingExposables.TrimExcess(); } var i = l.initer?.saveablesToPostLoad; if (i != null && i.Count == 0) i.TrimExcess(); } catch (Exception e) { ownMissing = "the loader's room: " + e.Message; }
        }
        static void Small<K, V>(Dictionary<K, V> d) { if (d != null && d.Count == 0) d.TrimExcess(); }

        // what this mod's own parts keep from one question to the next (the last map, the last bill, scratch lists): back to how it was at the start.
        // One region is enough to keep a whole old map: it knows its neighbours, and every region knows its things.
        static readonly (Type type, string field)[] own =
        {
            (typeof(CostMaps), "last"), (typeof(WeatherTiles), "last"), (typeof(WeatherTiles), "now"), (typeof(WeatherTiles), "room"), (typeof(MapChanges), "last"), (typeof(BeautyTiles), "note"), (typeof(EnoughYet), "bill"), (typeof(BillIngredientSortKeys), "lastBill"), (typeof(BillIngredientSortKeys), "buf"),
            (typeof(StatCacheFixes), "tmp"), (typeof(UnspawnedPawnsNoCopy), "mine"), (typeof(EnemiesNearbyNoAlloc), "state"), (typeof(PlantsLowerOrderWalk), "state"), (typeof(PlantsLowerOrderWalk), "walks"), (typeof(PlantsFast), "touched"), (typeof(MapGenBulkDespawn), "map"), (typeof(ReservationIndex), "lastGroups"),
            // parts added since then: the last map or fight each of them saw
            (typeof(KeptDraws), "lastD"), (typeof(KeptDraws), "last"), (typeof(KeptDraws), "parts"), (typeof(MapPieces), "thisTime"), (typeof(AutoAttackInRange), "real"), (typeof(AutoAttackInRange), "mine"), (typeof(MastersKnown), "masters"), (typeof(PawnTiles), "map"), (typeof(PeopleAround), "got"), (typeof(NameCheckMemo), "memo"),
            (typeof(Benchmark.PawnStates), "kids"), (typeof(MapSearch), "states"), (typeof(MapSearch), "last"), (typeof(MapSearch), "bufs"), (typeof(ListIndex), "currentLister"), (typeof(LoadMap), "later"), (typeof(LaterRemovals), "owner"), (typeof(LaterRemovals), "gone"), (typeof(KinNoAlloc), "familyStack"), (typeof(KinNoAlloc), "childStack"), (typeof(KinNoAlloc), "visited"),
            (typeof(RegionStepSkip), "moving"), (typeof(RegionStepSkip), "before"), (typeof(RegionStepSkip), "tmpA"), (typeof(RegionStepSkip), "tmpB"), (typeof(RegionStepSkip), "deferMap"), (typeof(ReachRegionsUnique), "seen"), (typeof(PlantClusterGrid), "active"), (typeof(PlantClusterGrid), "buckets"), (typeof(PlantsFast), "map"), (typeof(PlantsFast), "regs"), (typeof(PlantsFast), "todo"),
            (typeof(MapGenBulkDespawn), "pendingLists"), (typeof(MapGenBulkDespawn), "pendingSpawned"), (typeof(MapGenBulkDespawn), "reportedFor"), (typeof(MapGenBulkDespawn), "counterMap"),
            // and the benchmark's own
            (typeof(Benchmark.CombatTest), "colonists"), (typeof(Benchmark.CombatTest), "raiders"), (typeof(Benchmark.CombatTest), "sides"), (typeof(Benchmark.CostProbe), "map"), (typeof(Benchmark.CostProbe), "few"), (typeof(Benchmark.MapTiles), "tables"), (typeof(Benchmark.MapTiles), "last"), (typeof(Benchmark.PawnEvents), "map"), (typeof(Benchmark.PawnEvents), "made"), (typeof(Benchmark.PawnEvents), "second"),
            (typeof(Benchmark.PawnTableTest), "map"), (typeof(Benchmark.PawnTableTest), "pawnAt"), (typeof(Benchmark.PawnTableTest), "undraft"), (typeof(Benchmark.TileEvents), "map"), (typeof(Benchmark.TileEvents), "built"),
        };
        static List<FieldInfo> ownFields; public static string ownMissing = "";
        static void Mine()
        {
            if (ownFields == null) { ownFields = new List<FieldInfo>(); foreach (var (t, n) in own) { var f = t.GetField(n, SF); if (f == null) ownMissing += (ownMissing == "" ? "" : ", ") + t.Name + "." + n; else ownFields.Add(f); } }
            PlantsFast.Stop(""); TileOrder.Forget(); GroupPlaces.Used.Forget(); GroupsFast.Forget(); PatchesForget.Now(); LightsFast.Forget(); RiverDepths.Forget(); FireMarks.Empty();
            foreach (var f in ownFields) try { var v = f.GetValue(null); if (v == null) continue; if (v is BeautyTiles.Memo m) { Array.Clear(m.regs); Array.Clear(m.room); m.n = 0; m.rooms = -1; m.when = 0; m.since = -1; } else if (v is Array a) Array.Clear(a); else if (v is IList || Collection(v.GetType())) Empty(v); else if (!f.IsInitOnly) f.SetValue(null, null); } catch (Exception e) { ownMissing = f.DeclaringType.Name + "." + f.Name + ": " + e.Message; }
        }
        static readonly FieldInfo worldLayer = AccessTools.Field(typeof(GenWorld), "cachedLayer");
        static readonly FieldInfo toilPool = typeof(SimplePool<>).MakeGenericType(typeof(Toil)).GetField("freeItems", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        static void ForgetQuestNodes()
        {
            var seenNodes = new HashSet<object>(ReferenceEqualityComparer.Instance);
            var stack = new Stack<object>();
            foreach (var d in DefDatabase<QuestScriptDef>.AllDefsListForReading) if (d.root != null) stack.Push(d.root);
            while (stack.Count > 0 && seenNodes.Count < 100000)
            {
                var node = stack.Pop();
                if (!seenNodes.Add(node)) continue;
                for (var t = node.GetType(); t != null && t != typeof(object); t = t.BaseType)
                    foreach (var f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    {
                        var ft = f.FieldType;
                        if (typeof(RimWorld.QuestGen.QuestNode).IsAssignableFrom(ft)) { if (f.GetValue(node) is RimWorld.QuestGen.QuestNode c) stack.Push(c); }
                        else if (typeof(IEnumerable<RimWorld.QuestGen.QuestNode>).IsAssignableFrom(ft)) { if (f.GetValue(node) is IEnumerable<RimWorld.QuestGen.QuestNode> cs) foreach (var c in cs) if (c != null) stack.Push(c); }
                        else if (!ft.IsValueType && !ft.IsGenericType && GameType(ft) && f.GetValue(node) != null) { f.SetValue(node, null); questFields++; }
                    }
            }
        }
        static long questFields;

        static readonly FieldInfo slaveRebellion = AccessTools.Field(Named.Type("RimWorld.SlaveRebellionUtility"), "cachedCombinedSlaveRebellionMTB");
        static readonly FieldInfo gravship = AccessTools.Field(Named.Type("RimWorld.GravshipUtility"), "tmpMapToGravship");

        // one map is going away during play: drop it from the caches keyed by map
        public static void ForgetMap(Map map)
        {
            if (map == null) return;
            try
            {
                foreach (var d in DefDatabase<WorkGiverDef>.AllDefsListForReading)
                    if (workGiverOf(d) is WorkGiver_TakeToPen w && pensOf(w)?.Remove(map) == true) mapsDropped++;
                if (slaveRebellion?.GetValue(null) is IDictionary s && s.Contains(map)) { s.Remove(map); mapsDropped++; }
                if (gravship?.GetValue(null) is IDictionary g && g.Contains(map)) { g.Remove(map); mapsDropped++; }
            }
            catch { }
        }

        static readonly FieldInfo meditation = AccessTools.Field(Named.Type("RimWorld.MeditationFocusTypeAvailabilityCache"), "pawnCanUseMeditationTypeCached");
        public static void ForgetPawn(Pawn p)
        {
            try { if (meditation?.GetValue(null) is IDictionary d && d.Contains(p)) { d.Remove(p); pawnsDropped++; } } catch { }
        }

        // Leaving a colony for the main menu ends its maps, so that they give back what they have outside of the .NET memory (path finding, light, snow, the pictures of the ground). "Save and quit to main menu", the only way with one save per
        // colony (permadeath), leaves that out: the game forgets the maps without ending them, and that memory is gone for as long as the game runs (3.7 GB each time with 1300 x 20,832 tiles, 29 December). They are ended first now, the way the game does it elsewhere.
        public static int endedLate; static void EndOldMaps()
        {
            var g = Current.Game; if (g == null || g.Maps == null) return; bool open = false; foreach (var m in g.Maps) if (m != null && !m.Disposed) open = true; if (!open) return;
            var t = System.Diagnostics.Stopwatch.StartNew(); Exception wrong = null; foreach (var m in g.Maps) try { m?.Dispose(); } catch (Exception e) { wrong = e; }
            try { g.Dispose(); } catch (Exception e) { wrong = e; } endedLate++; if (wrong != null) Log.Warning("[Gone to Plaid] Ending the maps of the colony that was left, one part of it: " + wrong);
            Log.Message($"[Gone to Plaid] The maps of the colony that was left were ended, which the game leaves out with one save per colony ({t.Elapsed.TotalSeconds:0.0} s).");
        }

        [HarmonyPatch(typeof(MemoryUtility), nameof(MemoryUtility.ClearAllMapsAndWorld))]
        static class Patch_GameEnds
        {
            static bool Prepare() => PlaidMod.Settings.speedForgetGames;
            static void Prefix() { EndOldMaps(); OldGames.Note(); if (!keep) OldMaps.Note(); }
            static void Postfix() { if (!keep) { OldMaps.Empty(); ForgetGame(); again = 180; } }
        }

        [HarmonyPatch(typeof(MapDeiniter), nameof(MapDeiniter.Deinit))]
        static class Patch_MapEnds
        {
            static bool Prepare() => PlaidMod.Settings.speedForgetGames;
            static void Prefix(Map map) { if (!keep) ForgetMap(map); }
        }

        [HarmonyPatch(typeof(Pawn), nameof(Pawn.Discard))]
        static class Patch_PawnDiscarded
        {
            static bool Prepare() => PlaidMod.Settings.speedForgetGames;
            static void Postfix(Pawn __instance) { if (!keep) ForgetPawn(__instance); }
        }

        [HarmonyPatch]
        static class Patch_NextGame
        {
            static bool Prepare() => PlaidMod.Settings.speedForgetGames;
            static IEnumerable<MethodBase> TargetMethods() { yield return AccessTools.Method(typeof(Game), nameof(Game.LoadGame)); yield return AccessTools.Method(typeof(Game), nameof(Game.InitNewGame)); }
            [HarmonyPriority(Priority.First)] static void Prefix() { if (!keep) OldMaps.GiveBack(); }
        }

        // for the memory benchmark: behave like the game (keep what its statics hold) while this is set
        public static bool keep;
        public static string Describe() => fields == null ? "" : (ownMissing == "" ? "" : "PROBLEM: not let go of: " + ownMissing + "; ") + $"game statics emptied at game end: {games} games, {fieldsKnown} known + {fieldsSwept} scratch fields, {entries:N0} entries let go, {questFields} quest-node fields; {OldMaps.Report()}maps dropped from caches {mapsDropped}, discarded pawns dropped {pawnsDropped}; other static collections still holding a game's objects after the last game ended: {stillHeld}";
    }
}
