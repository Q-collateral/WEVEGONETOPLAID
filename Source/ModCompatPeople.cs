// The part of ModCompat about new people: which mods have a say in how somebody is made, and how this mod asks them.
//
// This mod makes people itself, from tables. A step (his genes, his clothes ...) is one function of the game, and other mods hang on to it in three places:
//  - Before and after it. That still runs, whoever does the step: this mod only stands in for the middle, and comes last.
//  - In the middle: the function itself is rewritten, or something it calls is changed. Those changes are rules ("this species can't have that gene"), and most of them are the same for everybody of a species. They are asked once and kept in the tables.
//  - Rules about single people (a synthetic body, the boss of a story, a species with genes of its own). Those people are left to the game, one by one; everybody else is still made here.
// A change in the middle that isn't in the table below leaves that step to the game, as before.
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace GoneToPlaid
{
    public static partial class ModCompat
    {
        static (string change, For where, string why)[] OfPeople() => new (string, For, string)[]
        {
            // ---------------- Humanoid Alien Races: what each species may have
            ("AlienRace.HarmonyPatches::GenerateTraitsForTranspiler", For.People, "Humanoid Alien Races: traits a species can't have; asked once for each species"),
            ("AlienRace.HarmonyPatches::GenerateTraitsTranspiler", For.People, "Humanoid Alien Races: traits a species can't have; asked once for each species"),
            ("AlienRace.HarmonyPatches::GenerateGenesTranspiler", For.People, "Humanoid Alien Races: genes of a species (those are left to the game) and its color of old hair (asked)"),
            ("AlienRace.HarmonyPatches::NotifyGenesChangedTranspiler", For.People, "Humanoid Alien Races: heads of a species; asked"),
            ("AlienRace.HarmonyPatches::SetXenotypePrefix", For.People, "Humanoid Alien Races: xenotypes a species can't be; asked once for each pair"),
            ("AlienRace.HarmonyPatches::AddGenePrefix", For.People, "Humanoid Alien Races: genes a species can't have; asked once for each"),
            ("AlienRace.HarmonyPatches::FinalLevelOfSkillTranspiler", For.People, "Humanoid Alien Races: skills by age for some species; those are left to the game"),
            ("AlienRace.HarmonyPatches::TryGenerateWeaponForTranspiler", For.People, "Humanoid Alien Races: weapons a species can't have; asked once for each"),
            ("AlienRace.HarmonyPatches::PawnCanWearPostfix", For.People, "Humanoid Alien Races: clothes a species can't wear; asked once for each"),
            ("AlienRace.HarmonyPatches::GenerationChanceParentPostfix", For.People, "Humanoid Alien Races: the chance of relatives; the game's function is asked, with this in it"),
            ("AlienRace.HarmonyPatches::GenerationChanceChildPostfix", For.People, "Humanoid Alien Races: the chance of relatives; the game's function is asked, with this in it"),
            ("AlienRace.HarmonyPatches::GenerationChanceSiblingPostfix", For.People, "Humanoid Alien Races: the chance of relatives; the game's function is asked, with this in it"),
            ("AlienRace.HarmonyPatches::WantsToUseStylePrefix", For.People, "Humanoid Alien Races: hair of a species; asked once for each group of people"),
            ("AlienRace.HarmonyPatches::WantsToUseStylePostfix", For.People, "Humanoid Alien Races: hair of a species; asked once for each group of people"),
            ("AlienRace.HarmonyPatches::TotalStyleItemLikelihoodPostfix", For.People, "Humanoid Alien Races: no hairstyle has no chance at all; asked once for each group of people"),
            ("AlienRace.HarmonyPatches::BodyReferenceTranspiler", For.People, "Humanoid Alien Races: the body of his own species instead of a human one; this mod always takes his own"),
            // ---------------- somebody's genes have changed: told once, when all of them are there (the game tells after each)
            ("VEF.Genes.VanillaExpandedFramework_Notify_GenesChanged_Patch::Postfix", For.People, "Vanilla Expanded Framework: size is worked out anew; told once"),
            ("VanillaPsycastsExpanded.Pawn_GeneTracker_Notify_GenesChanged_Patch::Postfix", For.People, "Vanilla Psycasts Expanded: looks at his paths again; told once"),
            ("BigAndSmall.NotifyGenesChanges::Notify_GenesChanged_Postfix", For.People, "Big and Small: size, hair and head are looked at again; told once"),
            ("MechanoidRepurposing.Patch_Pawn_GeneTracker_Notify_GenesChanged::Postfix", For.People, "Mechanoid Repurposing: a fitting head for an implant; told once"),
            ("MechanoidRepurposing.Patch_Pawn_GeneTracker_Notify_GenesChanged_ForceBodyType::Postfix", For.People, "Mechanoid Repurposing: a fitting body for an implant; told once"),
            ("SyntheticPersonality.PreserveChassisStyle::Prefix", For.People, "Synthetic Become Human: only for synthetic bodies, which are left to the game"),
            ("SyntheticPersonality.PreserveChassisStyle::Postfix", For.People, "Synthetic Become Human: only for synthetic bodies, which are left to the game"),
            ("SyntheticPersonality.RefreshStorageGenes::Postfix", For.People, "Synthetic Become Human: only for synthetic bodies, which are left to the game"),
            // ---------------- genes
            ("SyntheticPersonality.ChassisGenerationGenes::Transpiler", For.People, "Synthetic Become Human: only for synthetic bodies, which are left to the game"),
            ("SyntheticPersonality.EndogenousMarker::Prefix", For.People, "Synthetic Become Human: only for synthetic bodies, which are left to the game"),
            ("ArcnCharter.Patch_SetXenotype_ArcnTitle::Postfix", For.People, "Xenotype: Arcn: not while somebody is being made"),
            ("VanillaQuestsExpandedAncients.VanillaQuestsExpandedAncients_Pawn_GeneTracker_AddGene_Patch::Postfix", For.People, "Vanilla Quests Expanded - Ancients: a gene that changes a passion; xenotypes with such genes are left to the game"),
            ("BigAndSmall.PawnGeneColorsPatches::RandomSkinColorGene_Postfix", For.People, "Big and Small: colors of its own for some species; those are left to the game"),
            ("BigAndSmall.PawnGeneColorsPatches::RandomHairColorGeneFor_Postfix", For.People, "Big and Small: colors of its own for some species; those are left to the game"),
            // ---------------- skills
            ("TabulaRasa.Patch_PawnGenerator_FinalLevelOfSkill::Postfix", For.People, "Tabula Rasa: kinds of people with skills of their own; those are left to the game"),
            ("ArcnCharter.Patch_FinalLevelOfSkill_BossDemand::Postfix", For.People, "Xenotype: Arcn: one boss, who is left to the game"),
            // ---------------- implants
            ("EBSGFramework.HarmonyPatches::InstallInitialPartPostfix", For.People, "EBSG Framework: implants made of modules; those are left to the game"),
            ("sbz.Recipe.Recipe_InstallArtificialBodyPart_GetPartsToApplyOn_Patch::Postfix", For.People, "Archotech Brain: people with something in their brain; the game is asked about them"),
            ("sbz.Recipe.Recipe_InstallImplant_GetPartsToApplyOn_Patch::Postfix", For.People, "Archotech Brain: people with something in their brain; the game is asked about them"),
            // ---------------- weapons and clothes
            ("EccentricProjectiles.HarmonyPatches::PawnGeneratorPostProcessGeneratedGear_Postfix", For.People, "Foxy's Armory: only for weapons, and those are finished by the game's function, with this in it"),
            ("BigAndSmall.CanEquipPatches::PawnCanWear_Postfix", For.People, "Big and Small: clothes some bodies can't wear; those people are left to the game"),
            ("VEF.Things.VanillaExpandedFramework_ThingStuffPair_Commonality_Patch::Postfix", For.People, "Vanilla Expanded Framework: how often a material is used; asked once for each garment"),
            ("SyntheticPersonality.HairSelection+HairMenu::Postfix", For.People, "Synthetic Become Human: hair of synthetic bodies; asked once for each group of people"),
        };

        // ================================================================ is a mod that has to be asked really the one this was written for?
        static bool racesSeen, bodiesSeen, synthSeen, storySeen; static bool races, bodies2, synths, arcn;
        static Type alien, alienStory; static Func<ThingDef, ThingDef, bool> mayHold; static Func<XenotypeDef, ThingDef, bool> mayBe; static Func<GeneDef, ThingDef, bool, bool> mayHave; static MethodInfo mayGet; static Func<IEnumerable<HeadTypeDef>, Pawn, IEnumerable<HeadTypeDef>> headsOf; static Func<Color, Pawn, Color> oldHair; static Func<ThingDef, int[]> agesOf; static Action<Pawn> sortClothes, sortWeapons;
        static Func<Pawn, object> onlyWears; static FieldInfo ownSkins, ownHairs; static Type bodyExtension; static Func<ThingDef, bool> synthetic; static FieldInfo boss;
        static T Must<T>(T x, string what) where T : class => x ?? throw new Exception("no " + what);
        static MethodInfo M(Type t, string n, params Type[] of) => Must(AccessTools.Method(t, n, of.Length == 0 ? null : of), t.Name + "." + n);
        // Humanoid Alien Races. Only with all of its rules at hand; otherwise its changes count as unknown
        internal static bool Races
        {
            get
            {
                if (racesSeen) return races; lock (gate)
                {
                    if (racesSeen) return races; try
                    {
                        alien = AccessTools.TypeByName("AlienRace.ThingDef_AlienRace"); if (alien != null)
                        {
                            var h = Must(AccessTools.TypeByName("AlienRace.HarmonyPatches"), "HarmonyPatches"); var r = Must(AccessTools.TypeByName("AlienRace.RaceRestrictionSettings"), "rules"); alienStory = Must(AccessTools.TypeByName("AlienRace.AlienBackstoryDef"), "life stories");
                            mayHold = AccessTools.MethodDelegate<Func<ThingDef, ThingDef, bool>>(M(r, "CanEquip")); mayBe = AccessTools.MethodDelegate<Func<XenotypeDef, ThingDef, bool>>(M(r, "CanUseXenotype")); mayHave = AccessTools.MethodDelegate<Func<GeneDef, ThingDef, bool, bool>>(M(r, "CanHaveGene")); mayGet = Must(AccessTools.GetDeclaredMethods(r).FirstOrDefault(m => m.Name == "CanGetTrait" && m.GetParameters().Length == 4 && m.GetParameters()[1].ParameterType == typeof(ThingDef)), "CanGetTrait");
                            headsOf = AccessTools.MethodDelegate<Func<IEnumerable<HeadTypeDef>, Pawn, IEnumerable<HeadTypeDef>>>(M(h, "HeadTypeFilter")); oldHair = AccessTools.MethodDelegate<Func<Color, Pawn, Color>>(M(h, "OldHairColorHelper")); agesOf = AccessTools.MethodDelegate<Func<ThingDef, int[]>>(M(h, "GrowthMomentHelper", typeof(ThingDef)));
                            Must(General(alien), "settings"); foreach (var f in new[] { "raceGenes", "ageSkillFactorCurve", "disallowedTraits" }) Must(AccessTools.Field(General(alien).FieldType, f), f); Must(AccessTools.Field(alienStory, "disallowedTraitsChance"), "disallowedTraitsChance");
                            TakeOver(h); races = true;
                        }
                    }
                    catch (Exception e) { races = false; Say("Humanoid Alien Races: " + e.Message); }
                    racesSeen = true; return races;
                }
            }
        }
        static FieldInfo General(Type t) { var a = AccessTools.Field(t, "alienRace"); return a == null ? null : AccessTools.Field(a.FieldType, "generalSettings"); }
        static object OfRace(ThingDef race, string field) { var a = AccessTools.Field(alien, "alienRace").GetValue(race); var g = a == null ? null : General(alien).GetValue(a); return g == null ? null : AccessTools.Field(g.GetType(), field).GetValue(g); }
        static bool IsRace(ThingDef d) => Races && alien.IsInstanceOfType(d);

        // Big and Small: bodies that can't wear everything, colors of its own
        static bool Bodies
        {
            get
            {
                if (bodiesSeen) return bodies2; lock (gate)
                {
                    if (bodiesSeen) return bodies2; try
                    {
                        var s = AccessTools.TypeByName("BigAndSmall.HumanoidPawnScaler"); if (s != null)
                        {
                            bodyExtension = Must(AccessTools.TypeByName("BigAndSmall.PawnExtension"), "PawnExtension"); ownSkins = Must(AccessTools.Field(bodyExtension, "randomSkinGenes"), "randomSkinGenes"); ownHairs = Must(AccessTools.Field(bodyExtension, "randomHairGenes"), "randomHairGenes");
                            var m = Must(AccessTools.GetDeclaredMethods(s).FirstOrDefault(x => x.Name == "GetCache" && x.GetParameters().Length == 5 && x.GetParameters()[0].ParameterType == typeof(Pawn)), "GetCache"); if (!m.GetParameters().Skip(1).Select(p => p.ParameterType).SequenceEqual(new[] { typeof(bool), typeof(bool), typeof(int), typeof(bool) })) throw new Exception("GetCache is asked in another way"); var f = Must(AccessTools.Field(m.ReturnType, "apparelRestrictions"), "apparelRestrictions");
                            // (as it asks itself when somebody wants to put something on)
                            var d = new DynamicMethod("onlyWears", typeof(object), new[] { typeof(Pawn) }, typeof(ModCompat), true); var il = d.GetILGenerator(); var none = il.DefineLabel(); il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Ldc_I4_M1); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Call, m); il.Emit(OpCodes.Dup); il.Emit(OpCodes.Brfalse, none); il.Emit(OpCodes.Ldfld, f); il.MarkLabel(none); il.Emit(OpCodes.Ret); onlyWears = (Func<Pawn, object>)d.CreateDelegate(typeof(Func<Pawn, object>)); bodies2 = true;
                        }
                    }
                    catch (Exception e) { bodies2 = false; Say("Big and Small: " + e.Message); }
                    bodiesSeen = true; return bodies2;
                }
            }
        }
        static bool Synths { get { if (synthSeen) return synths; lock (gate) { if (synthSeen) return synths; try { var t = AccessTools.TypeByName("SyntheticPersonality.SyntheticModel"); if (t != null) { synthetic = AccessTools.MethodDelegate<Func<ThingDef, bool>>(M(t, "IsPersona", typeof(ThingDef))); synths = true; } } catch (Exception e) { synths = false; Say("Synthetic Become Human: " + e.Message); } synthSeen = true; return synths; } } }
        static bool Arcn { get { if (storySeen) return arcn; lock (gate) { if (storySeen) return arcn; try { var t = AccessTools.TypeByName("ArcnCharter.Patch_FinalLevelOfSkill_BossDemand"); if (t != null) { boss = Must(AccessTools.Field(t, "boss"), "boss"); arcn = boss.IsStatic && typeof(PawnKindDef).IsAssignableFrom(boss.FieldType); } } catch (Exception e) { arcn = false; Say("Xenotype: Arcn: " + e.Message); } storySeen = true; return arcn; } } }
        static bool ForPeople(string change) => change.StartsWith("AlienRace.") ? Races : change.StartsWith("BigAndSmall.") ? Bodies : change.StartsWith("SyntheticPersonality.") ? Synths : !change.StartsWith("ArcnCharter.Patch_Final") || Arcn;

        // Is the middle of this function rewritten by another mod, in a way this file doesn't know? (What comes before and after it doesn't matter to whoever does the step)
        internal static bool Rewritten(MethodBase m, For what)
        {
            var i = m == null ? null : Harmony.GetPatchInfo(m); if (i == null) return false; bool r = false; foreach (var p in i.Transpilers) { if (Optimizations.IsMine(p.owner) || OnlyPreviews(p)) continue; bool ok = Fine(p, what); if (!ok) r = true; lock (gate) (ok ? fine : unknown).Add(what + ": " + (m.DeclaringType?.Name ?? "?") + "." + m.Name + " (" + NameOf(p.PatchMethod) + ")"); } return r;
        }

        // ================================================================ what each species may have
        // traits: null if its rules throw dice (then the game does it)
        internal static bool TraitsBySpecies(ThingDef race) => !IsRace(race) || Certain(OfRace(race, "disallowedTraits") as IList);
        internal static bool TraitsByStory(BackstoryDef s) => s == null || !Races || !alienStory.IsInstanceOfType(s) || (AccessTools.Field(alienStory, "disallowedTraitsChance").GetValue(s) as IList) is not { Count: > 0 };
        internal static bool MayGet(TraitDef t, int degree, ThingDef race) => !Races || (bool)mayGet.Invoke(null, new object[] { t, race, degree, null });
        internal static int[] GrowthAges(ThingDef race) => Races ? agesOf(race) : GrowthUtility.GrowthMomentAges;
        // a rule with a chance of 100 and no choice in it
        static bool Certain(IList l) { if (l != null) foreach (var e in l) { if (e == null) return false; var t = e.GetType(); if (!(AccessTools.Field(t, "chance")?.GetValue(e) is float c) || c < 100f || (AccessTools.Field(t, "options")?.GetValue(e) as IList) is { Count: > 0 } || AccessTools.Field(t, "commonalityMale")?.GetValue(e) is float m && m >= 0f || AccessTools.Field(t, "commonalityFemale")?.GetValue(e) is float f && f >= 0f) return false; } return true; }
        // genes: can this species be this xenotype with all of its genes, and with every color of skin and hair? Otherwise the game does it
        internal static bool PlainGenes(ThingDef race, XenotypeDef x, GeneDef[] g, bool[] xeno, GeneDef[] skins, GeneDef[] hairs)
        {
            if (Synths && synthetic(race) || OwnColors((Def)race) || g.Any(d => OwnColors((Def)d))) return false; if (!Races) return true; if (!mayBe(x, race) || IsRace(race) && (OfRace(race, "raceGenes") as IList) is { Count: > 0 }) return false;
            for (int i = 0; i < g.Length; i++) if (!mayHave(g[i], race, xeno[i])) return false; return skins.All(s => mayHave(s, race, false)) && hairs.All(s => mayHave(s, race, false));
        }
        internal static bool OwnColors(Def d) { if (d?.modExtensions == null || !Bodies) return false; foreach (var e in d.modExtensions) if (bodyExtension.IsInstanceOfType(e) && ((ownSkins.GetValue(e) as IList) is { Count: > 0 } || (ownHairs.GetValue(e) as IList) is { Count: > 0 })) return true; return false; }
        static readonly ConcurrentDictionary<PawnKindDef, bool> colored = new ConcurrentDictionary<PawnKindDef, bool>(); internal static bool OwnColors(PawnKindDef k) => Bodies && colored.GetOrAdd(k, d => OwnColors((Def)d));
        internal static IEnumerable<HeadTypeDef> Heads(IEnumerable<HeadTypeDef> l, Pawn p) => Races ? headsOf(l, p) : l;
        internal static Color OldHair(Color c, Pawn p) => Races ? oldHair(c, p) : c;
        // skills
        static readonly ConcurrentDictionary<(ThingDef, PawnKindDef), bool> skilled = new ConcurrentDictionary<(ThingDef, PawnKindDef), bool>();
        internal static bool PlainSkills(Pawn p) => (!Arcn || !ReferenceEquals(boss.GetValue(null), p.kindDef)) && skilled.GetOrAdd((p.def, p.kindDef), k => !(IsRace(k.Item1) && OfRace(k.Item1, "ageSkillFactorCurve") != null) && !OwnSkills(k.Item2));
        static bool OwnSkills(PawnKindDef k) { if (k?.modExtensions == null) return false; foreach (var e in k.modExtensions) if (e != null && e.GetType().FullName == "TabulaRasa.DefModExt_PawnKindExtended") { var t = e.GetType(); if ((AccessTools.Field(t, "skillSettings")?.GetValue(e) as IList) is { Count: > 0 }) return true; } return false; }
        // implants
        static readonly ConcurrentDictionary<ThingDef, bool> modules = new ConcurrentDictionary<ThingDef, bool>(); static bool brainSeen, brain;
        internal static bool Module(ThingDef d) => modules.GetOrAdd(d, x => x.comps != null && x.comps.Any(c => c != null && c.GetType().FullName == "EBSGFramework.CompProperties_UseEffectHediffModule"));
        // (somebody with something in his brain: which parts are free for an implant is asked of the game)
        internal static bool AskAboutParts(Pawn p) { if (!brainSeen) { brain = AccessTools.TypeByName("sbz.Recipe.Recipe_InstallImplant_GetPartsToApplyOn_Patch") != null; brainSeen = true; } if (!brain) return false; var b = p.health.hediffSet.GetBrain(); if (b == null) return false; var l = p.health.hediffSet.hediffs; for (int i = 0; i < l.Count; i++) if (l[i].Part == b) return true; return false; }
        // weapons and clothes
        internal static bool MayHold(ThingDef weapon, ThingDef race) => !Races || mayHold(weapon, race);
        internal static bool OwnClothes(Pawn p) => Bodies && onlyWears(p) != null;

        // ================================================================ somebody's genes have changed
        // The other mods hear of it from the game's own function, with its middle left out: this mod has done that already.
        [ThreadStatic] static bool quiet; static bool toldSeen, told; static readonly Action<Pawn_GeneTracker, GeneDef> tell = AccessTools.MethodDelegate<Action<Pawn_GeneTracker, GeneDef>>(AccessTools.Method(typeof(Pawn_GeneTracker), "Notify_GenesChanged"));
        internal static void GenesChanged(Pawn_GeneTracker t, GeneDef d)
        {
            if (!toldSeen) { var i = Harmony.GetPatchInfo(AccessTools.Method(typeof(Pawn_GeneTracker), "Notify_GenesChanged")); told = i != null && (i.Prefixes.Any(p => !Optimizations.IsMine(p.owner)) || i.Postfixes.Any(p => !Optimizations.IsMine(p.owner))); toldSeen = true; }
            if (!told || d == null) return; quiet = true; try { tell(t, d); } finally { quiet = false; }
        }
        [HarmonyPatch(typeof(Pawn_GeneTracker), "Notify_GenesChanged")]
        static class Patch_Quiet { static bool Prepare() => PlaidMod.Settings.speedPeople; [HarmonyPriority(QuickPeople.AfterAll)] static bool Prefix() => !quiet; }

        // ================================================================ the race mod's sorting of clothes and weapons
        // For each person it copies the game's whole list of garments (and of weapons), takes out what the species can't have, and puts it back in at the end. The tables of this mod know the rule already, so the sorting is left out, and only done for somebody who is made by the game after all.
        // (It also changes the order of those lists. That's why the tables have copies of their own.)
        // (called before this mod changes anything)
        internal static void Early() { try { if (PlaidMod.Settings.speedPeople && Races) TakeOver(AccessTools.TypeByName("AlienRace.HarmonyPatches")); } catch (Exception e) { Say("Humanoid Alien Races: " + e.Message); } }
        internal static bool Sorted => clothesSorted; static bool clothesSorted, weaponsSorted, asked;
        static void TakeOver(Type h)
        {
            // (switched off and on again: everything of this mod was taken out in between)
            var c0 = M(h, "GenerateStartingApparelForPrefix"); if (Harmony.GetPatchInfo(c0) is { } was && was.Prefixes.Any(p => Optimizations.IsMine(p.owner))) return; var c1 = M(h, "GenerateStartingApparelForPostfix"); var w0 = M(h, "TryGenerateWeaponForPrefix"); var w1 = M(h, "TryGenerateWeaponForCleanup"); var o = Optimizations.harmony; HarmonyMethod P(string n) => new HarmonyMethod(typeof(ModCompat).GetMethod(n, BindingFlags.Static | BindingFlags.NonPublic));
            o.Patch(c0, prefix: P(nameof(BeforeClothes))); o.Patch(c1, prefix: P(nameof(AfterClothes))); o.Patch(w0, prefix: P(nameof(BeforeWeapon))); o.Patch(w1, prefix: P(nameof(AfterWeapon))); sortClothes = AccessTools.MethodDelegate<Action<Pawn>>(c0); sortWeapons = AccessTools.MethodDelegate<Action<Pawn>>(w0);
        }
        // The sorting can only be left out if its second half (putting back) is left out too. The runtime could have built that half into the game's function before this mod came; then the lists would grow with each person. So they are measured, and if one has grown, it is put right and the sorting is the race mod's again.
        static readonly AccessTools.FieldRef<List<ThingStuffPair>> allClothes = AccessTools.StaticFieldRefAccess<List<ThingStuffPair>>(AccessTools.Field(typeof(PawnApparelGenerator), "allApparelPairs")), allWeapons = AccessTools.StaticFieldRefAccess<List<ThingStuffPair>>(AccessTools.Field(typeof(PawnWeaponGenerator), "allWeaponPairs"));
        sealed class Whole { public List<ThingStuffPair> of; public ThingStuffPair[] all; } static Whole wholeClothes, wholeWeapons; static bool handedBack;
        static bool LeaveOut(List<ThingStuffPair> l, ref Whole w, ref bool sorted)
        {
            if (handedBack || l == null) return false; if (sorted)
            {   // the last one wasn't put back: because the game broke off in between (then something is missing), or because it was done without this mod hearing of it
                sorted = false; if (w == null || !ReferenceEquals(w.of, l)) return false; if (l.Count >= w.all.Length) { Hand(l, w, "its second half is done unheard"); return false; } l.Clear(); l.AddRange(w.all);
            }
            if (w == null || !ReferenceEquals(w.of, l)) { w = new Whole { of = l, all = l.ToArray() }; return true; } if (l.Count == w.all.Length) return true; Hand(l, w, "a list has " + l.Count + " instead of " + w.all.Length); return false;
        }
        static void Hand(List<ThingStuffPair> l, Whole w, string why) { handedBack = true; clothesSorted = weaponsSorted = false; if (w != null && ReferenceEquals(w.of, l)) { l.Clear(); l.AddRange(w.all); } Say("Humanoid Alien Races sorts clothes and weapons itself again, for each person: " + why); }
        public static string Sorting => !Races ? "" : handedBack ? "clothes and weapons are sorted for each person by Humanoid Alien Races" : "clothes and weapons aren't sorted for each person any more (Humanoid Alien Races)";
        static bool BeforeClothes() { if (!asked && QuickPeople.clothes.On && LeaveOut(allClothes(), ref wholeClothes, ref clothesSorted)) return false; Wardrobe.Now(); return clothesSorted = true; }
        static bool AfterClothes() { bool r = clothesSorted || handedBack; clothesSorted = false; return r; }
        static bool BeforeWeapon() { if (!asked && QuickPeople.weapons.On && LeaveOut(allWeapons(), ref wholeWeapons, ref weaponsSorted)) return false; return weaponsSorted = true; }
        static bool AfterWeapon() { bool r = weaponsSorted || handedBack; weaponsSorted = false; return r; }
        internal static void ClothesByGame(Pawn p) { if (!Races || clothesSorted || handedBack) return; asked = true; try { sortClothes(p); } finally { asked = false; } }
        internal static void WeaponByGame(Pawn p) { if (!Races || weaponsSorted || handedBack) return; asked = true; try { sortWeapons(p); } finally { asked = false; } }
    }
}
