// Slow parts of other mods while playing, found in recordings of a real colony (17 to 20 December 2026, up to 156 mods). The mod's own code still decides everything; here only the work that
// can't change the answer is left out. Each part stands alone, and where a mod's code looks different than expected it is left as it is.
//  1. Integrated Implants: each time a person looks for something to do, every implant ability that is out of ammo searched the map for it. Now the map's list of that ammo is asked first.
//  2. Milira Race: to find its sunlight towers it went through every thing on the map and compared names. Now it gets the game's list of that building.
//  3. Pick Up And Haul: its own search for a storage tile went through every tile of storage that is known to be full. Now that is passed over, as in the game's search (StorageRoom).
//  4. Mechanoid Repurposing: goes through all implants of a mech for shields, looks and captives, many times a tick. Now it is remembered whether there is anything to find.
//  5. Big and Small - Framework: collected all active genes of a person again for every body part whose picture is worked out. Now once per person.
//  6. Vehicle Map Framework: for each "is this still free?" it copied the map's whole list of reservations and went through the copy. Now only those of the thing asked about (ReservationIndex): with 150 people 12% of a tick.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using Verse;

namespace GoneToPlaid
{
    public static class ModPlay
    {
        public const string Id = "wevegone.toplaid.modplay"; static Harmony h; static bool on;
        public static readonly List<string> parts = new List<string>(), left = new List<string>();
        public static long ammoAsked, ammoSpared, towers, fullPassed, mechAsked, mechSpared, geneSets, genesKept;

        public static void Install()
        {
            if (on || PlaidMod.Settings?.speedModPlay != true) return; on = true; parts.Clear(); left.Clear(); h = new Harmony(Id);
            void Part(string name, string type, Action put) { if (Named.Type(type) == null) return; try { put(); parts.Add(name); } catch (Exception e) { left.Add(name + ": " + (e.InnerException ?? e).Message); } }
            Part("Integrated Implants, ammo", "LTS_Implants.LTS_CompAbilityEffect_Reloadable", Ammo);
            Part("Milira Race, sunlight towers", "Milira.WorkGiver_EmptySunLightFuelContainer", Towers);
            Part("Pick Up And Haul, full storage", "PickUpAndHaul.WorkGiver_HaulToInventory", Storage);
            Part("Mechanoid Repurposing, implants", "MechanoidRepurposing.ShieldBoostUtility", Mechs);
            Part("Big and Small, genes of a drawn person", "BigAndSmall.GeneHelpers", Genes);
            Part("Vehicle Map Framework, who has reserved it", "VehicleMapFramework.ReservationAcrossMapsUtility", Reserved);
            VehicleRoom.Off = false; VehicleRoom.Install();
        }
        public static void Uninstall() { if (!on) return; on = false; VehicleRoom.Off = true; try { h.UnpatchAll(Id); } catch (Exception e) { Log.Warning("[Gone to Plaid] Taking out the parts for other mods: " + e.Message); } Forget(); }
        // called when a game ends: nothing here may hold on to people of an old game
        public static void Forget() { Array.Clear(slots); scopePawn = null; scopeSet = null; scopeGenes = null; }
        public static string Report() => parts.Count == 0 && left.Count == 0 ? "" : $"other mods: {string.Join(", ", parts)}{(left.Count > 0 ? "; left as they are: " + string.Join("; ", left) : "")}; searches for ammo {ammoAsked:N0}, spared {ammoSpared:N0}; towers {towers:N0}; full storage passed over {fullPassed:N0}; questions about mechs' implants {mechAsked:N0}, spared {mechSpared:N0}; sets of genes {geneSets:N0}, used again {genesKept:N0}";

        static HarmonyMethod H(string n) => new HarmonyMethod(typeof(ModPlay), n);
        static Type T(string n) => Named.Type(n) ?? throw new Exception(n + " not found");
        static MethodInfo M(string type, string name, params Type[] args) => (args.Length == 0 ? AccessTools.DeclaredMethod(T(type), name) : AccessTools.DeclaredMethod(T(type), name, args)) ?? throw new Exception(name + " not found");
        static void Returns(MethodInfo m, Type t) { if (m.ReturnType != t) throw new Exception(m.Name + " gives something else than expected"); }

        // ---- 1. Integrated Implants
        static AccessTools.FieldRef<object, ThingDef> ammoDef; static AccessTools.FieldRef<object, int> ammoPerCharge;
        static void Ammo()
        {
            var m = M("LTS_Implants.LTS_CompAbilityEffect_Reloadable", "FindAmmo"); Returns(m, typeof(List<Thing>)); var p = T("LTS_Implants.LTS_CompProperties_AbilityReloadable");
            ammoDef = AccessTools.FieldRefAccess<ThingDef>(p, "ammoDef"); ammoPerCharge = AccessTools.FieldRefAccess<int>(p, "ammoCountPerCharge"); if (!Calls(m, typeof(RefuelWorkGiverUtility), "FindEnoughReservableThings")) throw new Exception("it searches in another way than expected");
            h.Patch(m, prefix: H(nameof(AmmoThere)));
        }
        // its search only takes spawned things of that kind and gives nothing when they are fewer than one charge needs. So with fewer on the whole map the answer is known
        public static bool AmmoThere(AbilityComp __instance, ref List<Thing> __result)
        {
            var map = __instance.parent?.pawn?.Map; var p = __instance.props; if (map == null || p == null) return true; var d = ammoDef(p); if (d == null || d.category != ThingCategory.Item) return true; int need = ammoPerCharge(p); if (need <= 0) return true;
            ammoAsked++; if (Enough(map.listerThings.ThingsOfDef(d), need)) return true; ammoSpared++; __result = null; return false;
        }
        public static bool Enough(List<Thing> l, int need) { long n = 0; for (int i = 0; i < l.Count; i++) { n += l[i].stackCount; if (n >= need) return true; } return false; }

        // ---- 2. Milira Race
        const string TowerName = "Milira_SunLightGatheringTower"; static ThingDef tower;
        static void Towers()
        {
            const string W = "Milira.WorkGiver_EmptySunLightFuelContainer"; var skip = M(W, "ShouldSkip"); var all = M(W, "PotentialWorkThingsGlobal"); Returns(skip, typeof(bool)); Returns(all, typeof(IEnumerable<Thing>));
            foreach (var m in new[] { skip, all }) if (!Calls(m, typeof(ListerThings), "get_AllThings")) throw new Exception(m.Name + " searches in another way than expected");
            if (!Texts(T(W)).Contains(TowerName)) throw new Exception("it looks for another building than expected"); tower = DefDatabase<ThingDef>.GetNamedSilentFail(TowerName);
            h.Patch(skip, prefix: H(nameof(NoTowers))); h.Patch(all, prefix: H(nameof(AllTowers)));
        }
        public static bool NoTowers(Pawn __0, ref bool __result) { towers++; __result = tower == null || __0.Map.listerThings.ThingsOfDef(tower).Count == 0; return false; }
        public static bool AllTowers(Pawn __0, ref IEnumerable<Thing> __result) { towers++; __result = tower == null ? new List<Thing>() : new List<Thing>(__0.Map.listerThings.ThingsOfDef(tower)); return false; }

        // ---- 3. Pick Up And Haul
        static readonly List<IntVec3> none = new List<IntVec3>(); static int swapped;
        // both of its checks copy the list of one or two maps and then only look at entries whose target is the one asked about; the groups hold exactly those, in the order of the list
        static void Reserved()
        {
            var t = T("VehicleMapFramework.ReservationAcrossMapsUtility"); var list = AccessTools.DeclaredField(t, "tmpReservations"); if (list?.FieldType != typeof(List<Verse.AI.ReservationManager.Reservation>)) throw new Exception("its list isn't there"); int n = 0;
            foreach (var m in AccessTools.GetDeclaredMethods(t)) if (m.Name is "CanReserve" or "CanReserveStack")
            {
                var a = m.GetParameters(); if (!m.IsStatic || a.Length < 2 || a[1].ParameterType != typeof(LocalTargetInfo)) throw new Exception(m.Name + " takes other things than expected"); if (!OnlyThisTarget(PatchProcessor.GetOriginalInstructions(m), list)) throw new Exception(m.Name + " looks at its list in another way than expected");
                swapped = 0; h.Patch(m, transpiler: H(nameof(SwapReserved))); if (swapped != 2) { h.Unpatch(m, HarmonyPatchType.All, Id); throw new Exception(m.Name + " looks different than expected (" + swapped + ")"); } n++;
            }
            if (n != 2) throw new Exception("found " + n + " of its 2 checks");
        }
        static readonly MethodInfo allReservations = AccessTools.PropertyGetter(typeof(Verse.AI.ReservationManager), "ReservationsReadOnly");
        // every entry that is taken from the list is first compared with the target asked about, and that target isn't changed on the way
        static bool OnlyThisTarget(List<CodeInstruction> l, FieldInfo list)
        {
            var target = AccessTools.PropertyGetter(typeof(Verse.AI.ReservationManager.Reservation), "Target"); var taken = l.Where(c => c.operand is MethodInfo q && q.DeclaringType != null && (q.Name == "get_Current" && q.ReturnType == typeof(Verse.AI.ReservationManager.Reservation) || q.Name == "get_Item" && q.DeclaringType == typeof(List<Verse.AI.ReservationManager.Reservation>))).Count(); int seen = 0;
            if (l.Any(c => (c.opcode == OpCodes.Starg || c.opcode == OpCodes.Starg_S) && (c.operand is int i && i == 1 || c.operand is byte b && b == 1 || c.operand is short w && w == 1 || c.operand is ParameterInfo p && p.Position == 1))) return false;
            for (int i = 0; i + 3 < l.Count; i++) if (l[i].Calls(target)) { if (l[i + 1].opcode != OpCodes.Ldarg_1 || !(l[i + 2].operand is MethodInfo q) || q.DeclaringType != typeof(LocalTargetInfo)) return false; bool eq = q.Name == "op_Equality" && (l[i + 3].opcode == OpCodes.Brfalse || l[i + 3].opcode == OpCodes.Brfalse_S), ne = q.Name == "op_Inequality" && (l[i + 3].opcode == OpCodes.Brtrue || l[i + 3].opcode == OpCodes.Brtrue_S); if (!eq && !ne) return false; seen++; }
            return seen > 0 && seen == taken && l.Count(c => c.Calls(allReservations)) == 2;
        }
        static IEnumerable<CodeInstruction> SwapReserved(IEnumerable<CodeInstruction> code)
        {
            foreach (var c in code) { if (!c.Calls(allReservations)) { yield return c; continue; } var load = new CodeInstruction(OpCodes.Ldarg_1); load.labels.AddRange(c.labels); load.blocks.AddRange(c.blocks); yield return load; yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(ReservationIndex), nameof(ReservationIndex.ForTarget))); swapped++; }
        }
        static void Storage()
        {
            var m = M("PickUpAndHaul.WorkGiver_HaulToInventory", "TryFindBestBetterStoreCellFor"); Returns(m, typeof(bool)); var a = m.GetParameters(); if (!m.IsStatic || a.Length != 6 || a[0].ParameterType != typeof(Thing) || a[2].ParameterType != typeof(Map)) throw new Exception("its search takes other things than expected");
            if (!Calls(m, typeof(StoreUtility), "IsGoodStoreCell")) throw new Exception("it tests tiles in another way than expected"); swapped = 0; h.Patch(m, transpiler: H(nameof(SwapCells))); if (swapped != 1) { h.Unpatch(m, HarmonyPatchType.All, Id); throw new Exception("its search looks different than expected (" + swapped + ")"); }
        }
        static IEnumerable<CodeInstruction> SwapCells(IEnumerable<CodeInstruction> code)
        {
            var cells = AccessTools.PropertyGetter(typeof(SlotGroup), nameof(SlotGroup.CellsList)); var l = code.ToList(); swapped = l.Count(c => c.Calls(cells)); if (swapped != 1) return l; var r = new List<CodeInstruction>();
            foreach (var c in l) if (c.Calls(cells)) { r.Add(new CodeInstruction(OpCodes.Ldarg_0) { labels = c.labels.ToList(), blocks = c.blocks }); r.Add(new CodeInstruction(OpCodes.Ldarg_2)); r.Add(CodeInstruction.Call(typeof(ModPlay), nameof(CellsFor))); } else r.Add(c); return r;
        }
        // a storage in which no tile could take the thing has no tiles to look at
        public static List<IntVec3> CellsFor(SlotGroup g, Thing t, Map map)
        {
            var l = g.CellsList; if (l.Count == 0 || Environment.CurrentManagedThreadId != SpeedCaches.mainThread || !StorageRoom.CantTake(g, l, map, t)) return l; fullPassed++; return none;
        }

        // ---- 4. Mechanoid Repurposing
        const int Shield = 1, Look = 2, Captive = 4; static Func<Def, object> shieldExt, lookExt; static Type captiveType;
        sealed class Known { public Pawn pawn; public List<Hediff> list; public int version, has; }
        static readonly Known[] slots = new Known[4096]; static readonly ConcurrentDictionary<HediffDef, int> kinds = new ConcurrentDictionary<HediffDef, int>(); static readonly ConcurrentDictionary<Type, bool> captives = new ConcurrentDictionary<Type, bool>(); static List<Type> exts;
        static void Mechs()
        {
            var f = typeof(float).MakeByRefType(); var boost = M("MechanoidRepurposing.ShieldBoostUtility", "Boost", typeof(Pawn), f, f, f); var look = M("MechanoidRepurposing.MechBodyGraphicUtility", "HediffFor", typeof(Pawn)); var hold = M("MechanoidRepurposing.ChimeraGrabUtility", "HoldingOf", typeof(Pawn)); captiveType = T("MechanoidRepurposing.Hediff_HoldingCaptive");
            exts = new List<Type> { T("MechanoidRepurposing.DefModExtension_ShieldBoost"), T("MechanoidRepurposing.DefModExtension_BodyGraphic") }; if (!typeof(Hediff).IsAssignableFrom(look.ReturnType) || !typeof(Hediff).IsAssignableFrom(hold.ReturnType)) throw new Exception("its functions give something else than expected"); kinds.Clear(); captives.Clear();
            if (!CallsGeneric(boost, exts[0]) || !CallsGeneric(look, exts[1])) throw new Exception("it looks for other implants than expected");
            h.Patch(boost, prefix: H(nameof(AnyShield))); h.Patch(look, prefix: H(nameof(AnyLook))); h.Patch(hold, prefix: H(nameof(AnyCaptive)));
        }
        static int KindOf(HediffDef d) => kinds.GetOrAdd(d, x => { int k = 0; if (x.modExtensions != null) foreach (var e in x.modExtensions) { if (exts[0].IsInstanceOfType(e)) k |= Shield; if (exts[1].IsInstanceOfType(e)) k |= Look; } return k; });
        // what there is to find among someone's implants and illnesses. The list counts its own changes, so a remembered answer is good as long as list and count are the same
        public static int Has(Pawn p)
        {
            var l = p?.health?.hediffSet?.hediffs; if (l == null) return Shield | Look | Captive; mechAsked++; int v = ListVersion<Hediff>.Of(l), at = p.thingIDNumber & 4095; var k = slots[at]; if (k != null && ReferenceEquals(k.pawn, p) && ReferenceEquals(k.list, l) && k.version == v) return k.has;
            int has = 0; for (int i = 0; i < l.Count; i++) { var x = l[i]; if (x?.def == null) return Shield | Look | Captive; has |= KindOf(x.def); if (captives.GetOrAdd(x.GetType(), t => captiveType.IsAssignableFrom(t))) has |= Captive; }
            slots[at] = new Known { pawn = p, list = l, version = v, has = has }; return has;
        }
        public static bool AnyShield(Pawn __0, ref float __1, ref float __2, ref float __3) { if ((Has(__0) & Shield) != 0) return true; mechSpared++; __1 = __2 = __3 = 0f; return false; }
        public static bool AnyLook(Pawn __0, ref object __result) { if ((Has(__0) & Look) != 0) return true; mechSpared++; __result = null; return false; }
        public static bool AnyCaptive(Pawn __0, ref object __result) { if ((Has(__0) & Captive) != 0) return true; mechSpared++; __result = null; return false; }

        // ---- 5. Big and Small
        [ThreadStatic] static int depth; [ThreadStatic] static Pawn scopePawn; [ThreadStatic] static HashSet<Gene> scopeSet; [ThreadStatic] static List<Gene> scopeGenes; [ThreadStatic] static int scopeVersion, scopeIlls;
        static void Genes()
        {
            var m = M("BigAndSmall.GeneHelpers", "GetAllActiveGenes", typeof(Pawn)); Returns(m, typeof(HashSet<Gene>)); if (!Calls(m, typeof(Gene), "get_Active")) throw new Exception("it collects genes in another way than expected");
            h.Patch(m, prefix: H(nameof(KnownGenes)), postfix: H(nameof(KeepGenes))); h.Patch(AccessTools.Method(typeof(PawnRenderTree), nameof(PawnRenderTree.EnsureInitialized)), prefix: H(nameof(Enter)), finalizer: H(nameof(Leave)));
        }
        // only while the pictures of one person are worked out, one body part after the other
        static void Enter() { if (depth++ == 0) { scopePawn = null; scopeSet = null; } }
        static void Leave() { if (depth > 0 && --depth == 0) { scopePawn = null; scopeSet = null; scopeGenes = null; } }
        static bool Same(Pawn p) { var l = p.genes?.GenesListForReading; return l != null && ReferenceEquals(l, scopeGenes) && ListVersion<Gene>.Of(l) == scopeVersion && Ills(p) == scopeIlls; }
        static int Ills(Pawn p) { var l = p.health?.hediffSet?.hediffs; return l == null ? -1 : ListVersion<Hediff>.Of(l); }
        public static bool KnownGenes(Pawn __0, ref HashSet<Gene> __result) { if (depth == 0 || __0 == null || scopeSet == null || !ReferenceEquals(scopePawn, __0) || !Same(__0)) return true; genesKept++; __result = scopeSet; return false; }
        public static void KeepGenes(Pawn __0, HashSet<Gene> __result) { if (depth == 0 || __0?.genes == null || __result == null || ReferenceEquals(__result, scopeSet)) return; geneSets++; scopeGenes = __0.genes.GenesListForReading; scopeVersion = ListVersion<Gene>.Of(scopeGenes); scopeIlls = Ills(__0); scopePawn = __0; scopeSet = __result; }

        // ---- does a function still do what it did when this was written?
        static List<CodeInstruction> CodeOf(MethodBase m) { try { return PatchProcessor.GetOriginalInstructions(m); } catch { return new List<CodeInstruction>(); } }
        internal static bool Calls(MethodBase m, Type type, string name) => CodeOf(m).Any(c => c.operand is MethodBase x && x.Name == name && x.DeclaringType == type);
        static bool CallsGeneric(MethodBase m, Type arg) => CodeOf(m).Any(c => c.operand is MethodInfo x && x.IsGenericMethod && x.GetGenericArguments().Contains(arg));
        static HashSet<string> Texts(Type t) { var r = new HashSet<string>(); foreach (var x in new[] { t }.Concat(t.GetNestedTypes(AccessTools.all))) foreach (var m in x.GetMethods(AccessTools.all).Where(m => m.DeclaringType == x)) foreach (var c in CodeOf(m)) if (c.operand is string s) r.Add(s); return r; }
    }
}
