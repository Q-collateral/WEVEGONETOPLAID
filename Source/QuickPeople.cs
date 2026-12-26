using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics.X86;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace GoneToPlaid
{
    // Making a person. The game does it in about twenty steps, and most of them go through everything there is (all names, all traits, all garments in all materials, all things) for each single person.
    // Here each step works from tables that are made once: what is allowed is a bit, prices are sorted, chances are added up beforehand. For each person a step takes one number from the game's dice and gets everything it needs out of that number.
    // So the same seed still gives the same person, but another one than without this mod. How often anything comes up is the same as in the game (compared outside the game, see ENGINEERING.md).
    // A step is left to the game when another mod changes it, when the game's own code has changed since this was written, or when somebody is asked for in an unusual way. Everything here can run on several cores at once: tables are only read, and new ones are made one at a time.
    public static class QuickPeople
    {
        public static bool Off;      // (tests)
        internal const int AfterAll = -1000;      // everybody else before the step is asked first (Harmony goes from high to low)
        internal static readonly object gate = new object();

        internal sealed class Step
        {
            readonly string name; readonly Func<MethodBase[]> of; int state; string why = ""; public long done, left;      // state: 0 not looked at, 1 ours, 2 the game's
            public Step(string name, Func<MethodBase[]> of) { this.name = name; this.of = of; all.Add(this); }
            public bool On { get { if (Off || !PlaidMod.Settings.speedPeople || state == 2) return false; return state == 1 || Look(); } }
            bool Look()
            {
                lock (gate)
                {
                    if (state != 0) return state == 1; var ms = of(); foreach (var m in ms) if (m == null) { Stop("this version of the game is different"); return false; } else if (ReferenceEquals(m, ms[0]) ? ModCompat.Rewritten(m, ModCompat.For.People) : ModCompat.Others(m, ModCompat.For.People)) { Stop("another mod changes " + m.DeclaringType.Name + "." + m.Name); return false; } else if (Known.TryGetValue(Full(m), out ulong s) && s != PawnTick.Shape(m)) { Stop("the game's " + m.DeclaringType.Name + "." + m.Name + " is different here"); return false; }
                    state = 1; return true;
                }
            }
            public void Stop(string because) { state = 2; why = because; } public string Why => why;
            public bool Broke(Exception e) { if (e is PeopleCores.NotHere) return false; Stop(e.GetType().Name + ": " + e.Message); Log.Warning("[Gone to Plaid] Making people, " + name + ": " + e + "\nThe game does this step itself from now on."); return true; }
            public override string ToString() => $"{name} {done:N0}{(left > 0 ? $" ({left:N0} left to the game)" : "")}{(why == "" ? "" : $" (off: {why})")}";
            public void Zero() => done = left = 0; public void Again() { if (state == 2 && why.StartsWith("another mod")) { state = 0; why = ""; } }
        }
        static readonly List<Step> all = new List<Step>(); public static void Zero() { foreach (var s in all) s.Zero(); Once.Zero(); QuickKin.Zero(); }
        public static string Report() => all.All(s => s.done + s.left == 0) ? "" : "people from tables: " + string.Join("; ", all.Where(s => s.done + s.left > 0)) + "; " + Once.Report() + QuickKin.Report();
        // for the settings: is it on, and which steps does the game do itself?
        public static string State() { if (!PlaidMod.Settings.speedPeople || Off) return "off"; var l = all.Where(s => s.Why != "").Select(s => s.ToString()).ToList(); return l.Count == 0 ? "on" : "on, except " + string.Join(", ", l); }
        internal static string Full(MethodBase m) => m.DeclaringType.Name + "." + m.Name + "/" + m.GetParameters().Length;
        internal static IEnumerable<MethodBase> Checked() => all.SelectMany(s => s.Methods()).Where(m => m != null);
        static MethodBase[] Methods(this Step s) => ((Func<MethodBase[]>)AccessTools.Field(typeof(Step), "of").GetValue(s))();
        // what is remembered about a game that is over (beliefs)
        public static void Forget() { QuickWeapons.Forget(); QuickKin.Forget(); Styles.Forget(); PeopleCores.Forget(); foreach (var s in all) s.Again(); }

        // the shapes of the functions these steps stand in for, as they are in the version of the game this was written for
        internal static readonly Dictionary<string, ulong> Known = new Dictionary<string, ulong>
        {
            ["ChildRelationUtility.GetParentAgeFactor/5"] = 0x69bdcf6f1b9f5642, ["ChildRelationUtility.XenotypesCompatible/2"] = 0x49a9ac2ad843f5c0, ["LovePartnerRelationUtility.LovePartnerRelationGenerationChance/4"] = 0xf97e389825c9c622, ["ParentRelationUtility.GetVirtualParent/2"] = 0x0142bb3c2fcb0106,
            ["ParentRelationUtility.HasSameParent/3"] = 0xc1146bb414462e3c, ["PawnApparelGenerator.CanUsePair/5"] = 0x03983eee7262628d, ["PawnApparelGenerator.CanUseStuff/2"] = 0x44b42d24941f0ac4, ["PawnApparelGenerator.GenerateSpecificRequiredApparel/3"] = 0x73f0e0d5575ecae3,
            ["PawnApparelGenerator.GenerateStartingApparelFor/2"] = 0xe457d5c9fd922dcc, ["PawnApparelGenerator.GenerateWorkingPossibleApparelSetFor/3"] = 0x03ab7725a6b62800, ["PawnBioAndNameGenerator.TryGetRandomUnusedSolidName/3"] = 0x15ee0bcaf99048da, ["PawnGenerator.FinalLevelOfSkill/3"] = 0xa3d7e13259251f34,
            ["PawnGenerator.GenerateGenes/3"] = 0x5a5bd2a64bb48f4e, ["PawnGenerator.GeneratePawnRelations/2"] = 0xbed7e1609094a605, ["PawnGenerator.GenerateSamples/3"] = 0x6fe972b4d143fae8, ["PawnGenerator.GenerateSkills/2"] = 0xd63521b7660833b3,
            ["PawnGenerator.GenerateTraits/2"] = 0x166bc4e3cf7253bd, ["PawnGenerator.GenerateTraitsFor/4"] = 0xa8700fe4398b2314, ["PawnGenerator.PostProcessGeneratedGear/2"] = 0x68020029de04f547, ["PawnGenerator.TryGenerateSexualityTraitFor/2"] = 0x7fa2c9f30daf9119,
            ["PawnHairColors.RandomHairColorGeneFor/1"] = 0xef7d41acfe2ccf19, ["PawnInventoryGenerator.GiveCombatEnhancingDrugs/1"] = 0xfb2da74d779b10a5, ["PawnRelationWorker_Child.GenerationChance/3"] = 0x112137848fac4ef2, ["PawnRelationWorker_Parent.GenerationChance/3"] = 0x6e69d618fa0efe98,
            ["PawnRelationWorker_Sibling.CreateRelation/3"] = 0x302cefcbcbcfe866, ["PawnRelationWorker_Sibling.GenerateParent/5"] = 0x3d300cc9f2687e3b, ["PawnRelationWorker_Sibling.GenerationChance/3"] = 0x2ccb2e35024d475d, ["PawnSkinColors.RandomSkinColorGene/1"] = 0xda85a65d854301be,
            ["PawnTechHediffsGenerator.GenerateTechHediffsFor/1"] = 0xe6a0d3d66b566a4d, ["PawnTechHediffsGenerator.InstallPart/2"] = 0xe6f636126f6a9bac, ["PawnWeaponGenerator.GetCommonality/2"] = 0x06f9c49ff682530e, ["PawnWeaponGenerator.GetWeaponCommonalityFromIdeo/2"] = 0xa36a1ebd3fc448f7,
            ["PawnWeaponGenerator.TryGenerateWeaponFor/2"] = 0xc671d0ae60ab881b, ["Pawn_GeneTracker.Notify_GenesChanged/1"] = 0x9c235efabd2d2d73, ["Pawn_GeneTracker.SetXenotype/1"] = 0xec76126c923586cc, ["Pawn_RelationsTracker.ElevateToVirtualRelation/1"] = 0xbb181b10ab3f9d82,
            ["PossibleApparelSet.GiveToPawn/1"] = 0x7ff1f9b9e020a7aa, ["Recipe_InstallArtificialBodyPart.GetPartsToApplyOn/2"] = 0x3e927bffbd4278d7, ["Recipe_InstallImplant.GetPartsToApplyOn/2"] = 0x3e927bffbd4278d7,
        };

        // ---------------------------------------------------------------- one number for each step, and what comes out of it
        internal static uint Number() => (uint)Rand.Int;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] internal static float F(uint r) => (r >> 8) * (1f / 16777216f);
        [MethodImpl(MethodImplOptions.AggressiveInlining)] internal static int Of(uint r, int n) => (int)((ulong)r * (uint)n >> 32);
        internal static uint Mix(uint seed, uint i)
        {
            uint k = i * 0xcc9e2d51u; k = BitOperations.RotateLeft(k, 15); k *= 0x1b873593u; uint h = seed ^ k; h = BitOperations.RotateLeft(h, 13); h = h * 5 + 0xe6546b64u;
            h ^= 0xa8f5c4dau; h ^= h >> 16; h *= 0x85ebca6bu; h ^= h >> 13; h *= 0xc2b2ae35u; return h ^ (h >> 16);
        }
        // how many of these (they are in order) are no more than the limit
        [MethodImpl(MethodImplOptions.AggressiveInlining)] internal static int Upto(float[] p, int from, int n, float limit) { int lo = from; while (n > 0) { int h = n >> 1; if (p[lo + h] <= limit) { lo += h + 1; n -= h + 1; } else n = h; } return lo - from; }
        // the place of the n-th bit that is set
        internal static int Nth(ulong m, int n) { if (Bmi2.X64.IsSupported) return BitOperations.TrailingZeroCount(Bmi2.X64.ParallelBitDeposit(1UL << n, m)); while (n-- > 0) m &= m - 1; return BitOperations.TrailingZeroCount(m); }
        // a table that is asked for by many and made by one
        internal static V Table<K, V>(ConcurrentDictionary<K, V> d, K key, Func<V> make) { if (d.TryGetValue(key, out var v)) return v; lock (gate) { if (d.TryGetValue(key, out v)) return v; return d[key] = make(); } }

        // ---------------------------------------------------------------- the places where the game's steps begin
        static bool Prepare() => PlaidMod.Settings.speedPeople;
        internal static readonly Step names = new Step("names", () => new MethodBase[] { AccessTools.Method(typeof(PawnBioAndNameGenerator), "TryGetRandomUnusedSolidName") });
        [HarmonyPatch(typeof(PawnBioAndNameGenerator), "TryGetRandomUnusedSolidName")]
        static class Patch_Name { static bool Prepare() => QuickPeople.Prepare(); [HarmonyPriority(AfterAll)] static bool Prefix(Gender __0, string __1, ref NameTriple __result) { if (!names.On || !Prefs.PreferredNames.NullOrEmpty()) return true; try { if (!QuickNames.Pick(__0, __1, Number(), out __result)) { names.left++; return true; } names.done++; return false; } catch (Exception e) when (names.Broke(e)) { return true; } } }

        internal static readonly Step traits = new Step("traits", () => new MethodBase[] { AccessTools.Method(typeof(PawnGenerator), "GenerateTraits"), AccessTools.Method(typeof(PawnGenerator), "GenerateTraitsFor"), AccessTools.Method(typeof(PawnGenerator), "TryGenerateSexualityTraitFor") });
        [HarmonyPatch(typeof(PawnGenerator), "GenerateTraits")]
        static class Patch_Traits { static bool Prepare() => QuickPeople.Prepare(); [HarmonyPriority(AfterAll)] static bool Prefix(Pawn __0, ref PawnGenerationRequest __1) { if (!traits.On || __0.story == null || __0.IsMutant) return true; if (!QuickTraits.Ready()) return true; try { if (!QuickTraits.Give(__0, ref __1, Number())) { traits.left++; return true; } traits.done++; return false; } catch (Exception e) when (traits.Broke(e)) { return true; } } }

        internal static readonly Step genes = new Step("genes and colors", () => new MethodBase[] { AccessTools.Method(typeof(PawnGenerator), "GenerateGenes"), AccessTools.Method(typeof(Pawn_GeneTracker), nameof(Pawn_GeneTracker.SetXenotype)), AccessTools.Method(typeof(Pawn_GeneTracker), "Notify_GenesChanged"), AccessTools.Method(typeof(PawnSkinColors), nameof(PawnSkinColors.RandomSkinColorGene)), AccessTools.Method(typeof(PawnHairColors), nameof(PawnHairColors.RandomHairColorGeneFor)) }.Concat(AccessTools.GetDeclaredMethods(typeof(Pawn_GeneTracker)).Where(m => m.Name == "AddGene")).ToArray());
        [HarmonyPatch(typeof(PawnGenerator), "GenerateGenes")]
        static class Patch_Genes
        {
            static bool Prepare() => QuickPeople.Prepare();
            [HarmonyPriority(AfterAll)] static bool Prefix(Pawn __0, XenotypeDef __1, ref PawnGenerationRequest __2)
            {
                if (!genes.On || !ModsConfig.BiotechActive || __0.genes == null || __0.story == null || __1 == null) return true; if (__2.ForcedCustomXenotype != null || !__2.ForcedXenogenes.NullOrEmpty() || !__2.ForcedEndogenes.NullOrEmpty() || __0.IsMutant || ModCompat.OwnColors(__0.kindDef) || !QuickGenes.Ready()) { genes.left++; return true; }
                try { if (!QuickGenes.Give(__0, __1, Number())) { genes.left++; return true; } genes.done++; return false; } catch (Exception e) when (genes.Broke(e)) { return true; }
            }
        }

        internal static readonly Step skills = new Step("skills", () => new MethodBase[] { AccessTools.Method(typeof(PawnGenerator), "GenerateSkills"), AccessTools.Method(typeof(PawnGenerator), "FinalLevelOfSkill") });
        [HarmonyPatch(typeof(PawnGenerator), "GenerateSkills")]
        static class Patch_Skills { static bool Prepare() => QuickPeople.Prepare(); [HarmonyPriority(AfterAll)] static bool Prefix(Pawn __0) { if (!skills.On || __0.skills == null || __0.story == null || __0.genes == null || __0.IsMutant || !QuickSkills.Ready()) return true; if (!ModCompat.PlainSkills(__0)) { skills.left++; return true; } try { if (!QuickSkills.Give(__0, Number())) { skills.left++; return true; } skills.done++; return false; } catch (Exception e) when (skills.Broke(e)) { return true; } } }

        internal static readonly Step implants = new Step("implants", () => new MethodBase[] { AccessTools.Method(typeof(PawnTechHediffsGenerator), nameof(PawnTechHediffsGenerator.GenerateTechHediffsFor)), AccessTools.Method(typeof(PawnTechHediffsGenerator), "InstallPart"), AccessTools.Method(typeof(Recipe_InstallArtificialBodyPart), "GetPartsToApplyOn"), AccessTools.Method(typeof(Recipe_InstallImplant), "GetPartsToApplyOn") });
        [HarmonyPatch(typeof(PawnTechHediffsGenerator), nameof(PawnTechHediffsGenerator.GenerateTechHediffsFor))]
        static class Patch_Implants { static bool Prepare() => QuickPeople.Prepare(); [HarmonyPriority(AfterAll)] static bool Prefix(Pawn __0) { if (!implants.On) return true; try { QuickImplants.Give(__0, Number()); implants.done++; return false; } catch (Exception e) when (implants.Broke(e)) { return true; } } }

        internal static readonly Step weapons = new Step("weapons", () => new MethodBase[] { AccessTools.Method(typeof(PawnWeaponGenerator), nameof(PawnWeaponGenerator.TryGenerateWeaponFor)), AccessTools.Method(typeof(PawnWeaponGenerator), "GetCommonality"), AccessTools.Method(typeof(PawnWeaponGenerator), "GetWeaponCommonalityFromIdeo") });
        [HarmonyPatch(typeof(PawnWeaponGenerator), nameof(PawnWeaponGenerator.TryGenerateWeaponFor))]
        static class Patch_Weapon { static bool Prepare() => QuickPeople.Prepare(); [HarmonyPriority(AfterAll)] static bool Prefix(Pawn __0, ref PawnGenerationRequest __1) { if (!weapons.On) return true; try { QuickWeapons.Give(__0, ref __1, Number()); weapons.done++; return false; } catch (Exception e) when (weapons.Broke(e)) { } ModCompat.WeaponByGame(__0); return true; } }

        internal static readonly Step drugs = new Step("drugs for a fight", () => new MethodBase[] { AccessTools.Method(typeof(PawnInventoryGenerator), "GiveCombatEnhancingDrugs") });
        [HarmonyPatch(typeof(PawnInventoryGenerator), "GiveCombatEnhancingDrugs")]
        static class Patch_Drugs { static bool Prepare() => QuickPeople.Prepare(); [HarmonyPriority(AfterAll)] static bool Prefix(Pawn __0) { if (!drugs.On) return true; try { QuickDrugs.Give(__0, Number()); drugs.done++; return false; } catch (Exception e) when (drugs.Broke(e)) { return true; } } }

        internal static readonly Step clothes = new Step("clothes", () => new MethodBase[] { AccessTools.Method(typeof(PawnApparelGenerator), nameof(PawnApparelGenerator.GenerateStartingApparelFor)), AccessTools.Method(typeof(PawnApparelGenerator), "GenerateWorkingPossibleApparelSetFor"), AccessTools.Method(typeof(PawnApparelGenerator), "GenerateSpecificRequiredApparel"), AccessTools.Method(typeof(PawnApparelGenerator), "CanUsePair"), AccessTools.Method(typeof(PawnApparelGenerator), "CanUseStuff"), AccessTools.Method(typeof(PawnApparelGenerator).GetNestedType("PossibleApparelSet", AccessTools.all), "GiveToPawn"), AccessTools.Method(typeof(PawnGenerator), "PostProcessGeneratedGear") });
        [HarmonyPatch(typeof(PawnApparelGenerator), nameof(PawnApparelGenerator.GenerateStartingApparelFor))]
        static class Patch_Clothes { static bool Prepare() => QuickPeople.Prepare(); [HarmonyPriority(AfterAll)] static bool Prefix(Pawn __0, ref PawnGenerationRequest __1) { if (!clothes.On) return true; try { if (QuickClothes.Give(__0, ref __1)) { clothes.done++; return false; } clothes.left++; } catch (Exception e) when (clothes.Broke(e)) { } ModCompat.ClothesByGame(__0); return true; } }
    }

    // ================================================================ names
    // For one name the game puts all 13,854 ready-made ones in a new order and takes the first that is free. Here: one at random; is it free? otherwise another one. A name with a certain last name comes from a list for that last name.
    static class QuickNames
    {
        static volatile NameTriple[][] lists; static Dictionary<string, int[]>[] byLast; static int counted;      // men, women, either; in the order of the alphabet, so that it doesn't matter what the game did to its lists before
        static NameTriple[][] Lists()
        {
            var l = lists; if (l != null) return l; lock (QuickPeople.gate)
            {
                if (lists != null) return lists; var r = new NameTriple[3][]; for (int g = 0; g < 3; g++) { r[g] = PawnNameDatabaseSolid.GetListForGender((GenderPossibility)g).ToArray(); Array.Sort(r[g], (x, y) => { int d = string.CompareOrdinal(x.First, y.First); if (d == 0) d = string.CompareOrdinal(x.Last, y.Last); return d != 0 ? d : string.CompareOrdinal(x.Nick, y.Nick); }); }
                byLast = r.Select(x => x.Select((n, i) => (last: n.Last ?? "", i)).GroupBy(n => n.last).ToDictionary(n => n.Key, n => n.Select(k => k.i).ToArray())).ToArray(); return lists = r;
            }
        }
        public static bool Pick(Gender sex, string last, uint number, out NameTriple name)
        {
            name = null; var l = Lists(); int own = sex == Gender.Male ? 0 : 1; float either = (l[2].Length + 0.1f) / (l[own].Length + l[2].Length + 0.1f); int w = QuickPeople.F(QuickPeople.Mix(number, 0)) < either ? 2 : own; var from = l[w]; if (from.Length == 0) return false;
            if (last != null) { if (!byLast[w].TryGetValue(last, out var c)) return true; int s = QuickPeople.Of(QuickPeople.Mix(number, 1), c.Length); for (int k = 0; k < c.Length; k++) { var n = from[c[(s + k) % c.Length]]; if (!n.UsedThisGame) { name = n; return true; } } return true; }
            for (uint k = 1; k < 40; k++) { var n = from[QuickPeople.Of(QuickPeople.Mix(number, k), from.Length)]; if (!n.UsedThisGame) { name = n; return true; } }
            int at = QuickPeople.Of(QuickPeople.Mix(number, 99), from.Length); for (int k = 0; k < from.Length; k++) { var n = from[(at + k) % from.Length]; if (!n.UsedThisGame) { name = n; return true; } } return true;
        }
    }

    // ================================================================ traits
    // Each trait in each degree is a bit (73 of them in the game). What a life story, a kind of person, his enemies or another trait rule out is one row of bits, and what is left is one AND. Then one die over the chances added up; is the bit set? otherwise another die (1.07 dice for each trait).
    static class QuickTraits
    {
        static volatile bool ready; static TraitDef[] def; static int[] degree; static float[][] sum; static int n, W; static ulong[][] apart, byTag; static ulong[] everyOne, notHostile, risky, noGrowth; static Dictionary<TraitDef, ulong[]> ofDef; static float[] noneW; static TraitDef[] sexual;
        static readonly ConcurrentDictionary<BackstoryDef, ulong[]> story = new ConcurrentDictionary<BackstoryDef, ulong[]>(); static readonly ConcurrentDictionary<ThingDef, (bool leave, ulong[] may, int[] ages)> species = new ConcurrentDictionary<ThingDef, (bool, ulong[], int[])>(); static readonly ConcurrentDictionary<BackstoryDef, bool> dice = new ConcurrentDictionary<BackstoryDef, bool>(); static readonly ConcurrentDictionary<PawnKindDef, ulong[]> kind = new ConcurrentDictionary<PawnKindDef, ulong[]>();
        static ulong[] Bits(Func<int, bool> f) { var b = new ulong[W]; for (int i = 0; i < n; i++) if (f(i)) b[i >> 6] |= 1UL << i; return b; }
        public static bool Ready() { if (ready) return true; lock (QuickPeople.gate) { if (ready) return true; try { Build(); return ready = true; } catch (Exception e) when (QuickPeople.traits.Broke(e)) { return false; } } }
        static void Build()
        {
            var all = DefDatabase<TraitDef>.AllDefsListForReading; var d = new List<TraitDef>(); var g = new List<int>(); var share = new List<float>(); foreach (var t in all) { float whole = t.degreeDatas.Sum(x => x.commonality); foreach (var x in t.degreeDatas) { d.Add(t); g.Add(x.degree); share.Add(t.degreeDatas.Count == 1 ? 1f : x.commonality / whole); } }
            def = d.ToArray(); degree = g.ToArray(); n = def.Length; W = (n + 63) / 64; sum = new float[2][]; for (int s = 0; s < 2; s++) { sum[s] = new float[n]; float a = 0f; for (int i = 0; i < n; i++) sum[s][i] = a += def[i].GetGenderSpecificCommonality(s == 0 ? Gender.Male : Gender.Female) * share[i]; }
            everyOne = Bits(_ => true); apart = new ulong[n][]; for (int i = 0; i < n; i++) apart[i] = Bits(j => def[j] == def[i] || def[i].ConflictsWith(def[j])); ofDef = all.ToDictionary(t => t, t => Bits(j => def[j] == t || t.ConflictsWith(def[j]))); notHostile = Bits(i => !def[i].allowOnHostileSpawn);
            sexual = new[] { TraitDefOf.Gay, TraitDefOf.Bisexual, TraitDefOf.Asexual }; noGrowth = Bits(i => sexual.Contains(def[i])); noneW = new float[2]; for (int s = 0; s < 2; s++) { var gg = s == 0 ? Gender.Male : Gender.Female; noneW[s] = all.Where(t => !sexual.Contains(t)).Sum(t => t.GetGenderSpecificCommonality(gg)); }
            // these can push the point where somebody breaks down up: asked for exactly
            risky = Bits(i => new Trait(def[i], degree[i]).OffsetOfStat(StatDefOf.MentalBreakThreshold) > 0f || new Trait(def[i], degree[i]).MultiplierOfStat(StatDefOf.MentalBreakThreshold) > 1f);
            byTag = new ulong[32][]; for (int b = 0; b < 32; b++) { var tag = (WorkTags)(1 << b); byTag[b] = Bits(i => (def[i].requiredWorkTags & tag) != 0 || def[i].requiredWorkTypes != null && def[i].requiredWorkTypes.Any(w => (w.workTags & tag) != 0)); }
        }
        static ulong[] Kind(PawnKindDef k) => QuickPeople.Table(kind, k, () => Bits(i => !(k.disallowedTraits != null && k.disallowedTraits.Contains(def[i])) && !(k.disallowedTraitsWithDegree != null && k.disallowedTraitsWithDegree.Any(r => r.def == def[i] && (!r.degree.HasValue || r.degree.Value == degree[i]))) && (def[i].disabledWorkTags & k.requiredWorkTags) == 0));
        static ulong[] Story(BackstoryDef s) => s == null ? everyOne : QuickPeople.Table(story, s, () => Bits(i => !s.DisallowsTrait(def[i], degree[i])));

        static bool ByDice(BackstoryDef b) => b != null && !dice.GetOrAdd(b, x => ModCompat.TraitsByStory(x));
        // what his species can have, and the ages at which it grows (races of other mods)
        static (bool leave, ulong[] may, int[] ages) Species(ThingDef d) { if (species.TryGetValue(d, out var r)) return r; lock (QuickPeople.gate) return species[d] = ModCompat.TraitsBySpecies(d) ? (false, Bits(i => ModCompat.MayGet(def[i], degree[i], d)), ModCompat.GrowthAges(d)) : (true, everyOne, GrowthUtility.GrowthMomentAges); }

        // (as PawnGenerator.GenerateTraits; the traits that are forced are given in the same way)
        public static bool Give(Pawn p, ref PawnGenerationRequest q, uint number)
        {
            if (q.AllowedDevelopmentalStages.Newborn()) return true; var own = Species(p.def); if (own.leave) return false; if (ByDice(p.story.Childhood) || ByDice(p.story.Adulthood)) return false; var ages = own.ages; var ts = p.story.traits; var k = p.kindDef; if (k.forcedTraits != null) foreach (var r in k.forcedTraits) ts.GainTrait(new Trait(r.def, r.degree ?? 0, forced: true)); if (q.ForcedTraits != null) foreach (var t in q.ForcedTraits) if (t != null && !ts.HasTrait(t)) ts.GainTrait(new Trait(t, 0, forced: true)); Told(p, p.story.Childhood, ref q); Told(p, p.story.Adulthood, ref q);
            // how many: one for each of the ages 7, 10 and 13 he has passed, 1 to 3 at most, unless the request says otherwise
            int had = ts.allTraits.Count, age = p.ageTracker.AgeBiologicalYears, want = Math.Min(ages.Length, 1 + QuickPeople.Of(QuickPeople.Mix(number, 0), 3)); if (q.MinimumAgeTraits > 0) want = Math.Max(want, had + q.MinimumAgeTraits); if (q.MaximumAgeTraits >= 0) want = Math.Min(want, had + q.MaximumAgeTraits); int moments = 0; foreach (int a in ages) if (a <= age) moments++; want = Math.Min(want, had + moments);
            int sx = p.gender == Gender.Female ? 1 : 0; uint die = 1; if (had < want)
            {
                var s = sum[sx]; float all = s[n - 1]; Span<ulong> may = stackalloc ulong[W]; var kb = Kind(k); var ca = Story(p.story.Childhood); var ad = Story(p.story.Adulthood); var not = ModsConfig.BiotechActive ? noGrowth : null; for (int w = 0; w < W; w++) { may[w] = kb[w] & ca[w] & ad[w] & own.may[w]; if (not != null) may[w] &= ~not[w]; }
                if (q.ProhibitedTraits != null) foreach (var t in q.ProhibitedTraits) for (int i = 0; i < n; i++) if (def[i] == t) may[i >> 6] &= ~(1UL << i); if (q.Faction != null && Faction.OfPlayerSilentFail != null && q.Faction.HostileTo(Faction.OfPlayer)) for (int w = 0; w < W; w++) may[w] &= ~notHostile[w]; if (!q.AllowGay) for (int i = 0; i < n; i++) if (def[i] == TraitDefOf.Gay) may[i >> 6] &= ~(1UL << i);
                foreach (var t in ts.allTraits) if (ofDef.TryGetValue(t.def, out var c)) for (int w = 0; w < W; w++) may[w] &= ~c[w]; Block(may, p.CombinedDisabledWorkTags); bool risk = false; int guard = 0;
                while (ts.allTraits.Count < want && guard++ < 200)
                {
                    int i = -1; for (int tries = 0; tries < 24; tries++) { int c = Math.Min(QuickPeople.Upto(s, 0, n, QuickPeople.F(QuickPeople.Mix(number, die++)) * all), n - 1); if ((may[c >> 6] >> c & 1) != 0) { i = c; break; } }
                    if (i < 0) { float left = 0f; for (int c = 0; c < n; c++) if ((may[c >> 6] >> c & 1) != 0) left += s[c] - (c == 0 ? 0f : s[c - 1]); if (left <= 0f) break; float r = QuickPeople.F(QuickPeople.Mix(number, die++)) * left; for (int c = 0; c < n; c++) if ((may[c >> 6] >> c & 1) != 0) { i = c; r -= s[c] - (c == 0 ? 0f : s[c - 1]); if (r < 0f) break; } }
                    var t = new Trait(def[i], degree[i]); if (risk || (risky[i >> 6] >> i & 1) != 0) { risk = true; var mb = p.mindState?.mentalBreaker; if (mb != null && (mb.BreakThresholdMinor + t.OffsetOfStat(StatDefOf.MentalBreakThreshold)) * t.MultiplierOfStat(StatDefOf.MentalBreakThreshold) > 0.5f) { may[i >> 6] &= ~(1UL << i); continue; } }
                    ts.GainTrait(t); var ap = apart[i]; for (int w = 0; w < W; w++) may[w] &= ~ap[w]; if (def[i].disabledWorkTags != 0) Block(may, def[i].disabledWorkTags);
                }
            }
            if (q.AllowGay && (LovePartnerRelationUtility.HasAnyLovePartnerOfTheSameGender(p) || LovePartnerRelationUtility.HasAnyExLovePartnerOfTheSameGender(p))) ts.GainTrait(new Trait(TraitDefOf.Gay, PawnGenerator.RandomTraitDegree(TraitDefOf.Gay))); if (ModsConfig.BiotechActive && age < 13) return true; foreach (var t in ts.allTraits) if (t.def == sexual[0] || t.def == sexual[1] || t.def == sexual[2]) return true;
            // whom he likes, by the chances of these three against all the others together
            { var g = p.gender; float a = noneW[sx], b = q.AllowGay ? sexual[0].GetGenderSpecificCommonality(g) : 0f, c = sexual[1].GetGenderSpecificCommonality(g), e = sexual[2].GetGenderSpecificCommonality(g), r = QuickPeople.F(QuickPeople.Mix(number, 900)) * (a + b + c + e); var t = r < a ? null : r < a + b ? sexual[0] : r < a + b + c ? sexual[1] : sexual[2]; if (t != null) ts.GainTrait(new Trait(t, t.degreeDatas.Count == 1 ? t.degreeDatas[0].degree : PawnGenerator.RandomTraitDegree(t))); }
            return true;
        }
        static void Block(Span<ulong> may, WorkTags off) { for (uint t = (uint)off; t != 0; t &= t - 1) { var b = byTag[BitOperations.TrailingZeroCount(t)]; for (int w = 0; w < may.Length; w++) may[w] &= ~b[w]; } }
        static void Told(Pawn p, BackstoryDef s, ref PawnGenerationRequest q)
        {
            if (s?.forcedTraits == null) return; var k = q.KindDef; foreach (var x in s.forcedTraits)
            {
                if (x.def == null || k.disallowedTraits.NotNullAndContains(x.def) || k.disallowedTraitsWithDegree != null && k.disallowedTraitsWithDegree.Any(r => r.def == x.def && (!r.degree.HasValue || r.degree.Value == x.degree)) || p.story.traits.HasTrait(x.def) || q.ProhibitedTraits != null && q.ProhibitedTraits.Contains(x.def)) continue;
                p.story.traits.GainTrait(new Trait(x.def, x.degree));
            }
        }
    }
}
