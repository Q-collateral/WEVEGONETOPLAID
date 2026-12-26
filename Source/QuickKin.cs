using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace GoneToPlaid
{
    // ================================================================ relatives
    // For every new person the game draws 40 lots (somebody and a kind of relation: parent, child, brother or sister) and works out the chance of each, then takes one of them or nobody; and the same again for partners.
    //  - Which species can be family is one bit set for each species: the same one, or two that don't inherit their genes. (Species made by the player are compared gene by gene, by the game.) Age, sex and whom somebody likes are looked at next. Half of the lots end there, before anything is worked out.
    //  - Brothers and sisters are whoever has the same mother and father, so for two strangers the game makes two more people. Nobody ever sees them: the social tab only shows people the player has met, and the game throws them away again within hours, keeping a small record (number, sex, name, whose parent).
    //    Here that record is made right away. Somebody who joins the player's people gets real parents again.
    public static class QuickKin
    {
        static readonly QuickPeople.Step kin = new QuickPeople.Step("relatives", () => new MethodBase[] { AccessTools.Method(typeof(PawnGenerator), "GeneratePawnRelations"), AccessTools.Method(typeof(PawnGenerator), "GenerateSamples"), AccessTools.Method(typeof(ChildRelationUtility), nameof(ChildRelationUtility.XenotypesCompatible)), AccessTools.Method(typeof(ChildRelationUtility), "GetParentAgeFactor"), AccessTools.Method(typeof(LovePartnerRelationUtility), nameof(LovePartnerRelationUtility.LovePartnerRelationGenerationChance)), AccessTools.Method(typeof(PawnRelationWorker_Parent), "GenerationChance"), AccessTools.Method(typeof(PawnRelationWorker_Child), "GenerationChance"), AccessTools.Method(typeof(PawnRelationWorker_Sibling), "GenerationChance") });
        static readonly QuickPeople.Step parents = new QuickPeople.Step("parents as a record", () => new MethodBase[] { AccessTools.Method(typeof(PawnRelationWorker_Sibling), "CreateRelation"), AccessTools.Method(typeof(PawnRelationWorker_Sibling), "GenerateParent"), AccessTools.Method(typeof(ParentRelationUtility), "HasSameParent"), AccessTools.Method(typeof(ParentRelationUtility), "GetVirtualParent"), AccessTools.Method(typeof(Pawn_RelationsTracker), "ElevateToVirtualRelation") });
        static long lots, skipped, records, grown; public static void Zero() => lots = skipped = records = grown = 0; public static string Report() => lots + records == 0 ? "" : $"; lots drawn {lots:N0}, of them out at a glance {skipped:N0}; parents kept as a record {records:N0}, made after all {grown:N0}";

        static PawnRelationDef[] blood, love; static int parent = -1, child = -1, sibling = -1; static bool HasRecord(Pawn o) => o.relations != null && kept(o.relations).Count > 0; static ByDef<XenotypeDef, (int number, ulong[] with)> family; static bool ready; const int Lots = 40;
        static bool Ready()
        {
            if (ready) return true; try
            {
                blood = (PawnRelationDef[])AccessTools.Field(typeof(PawnGenerator), "relationsGeneratableBlood").GetValue(null); love = (PawnRelationDef[])AccessTools.Field(typeof(PawnGenerator), "relationsGeneratableNonblood").GetValue(null);
                parent = Array.FindIndex(blood, r => r.Worker.GetType() == typeof(PawnRelationWorker_Parent)); child = Array.FindIndex(blood, r => r.Worker.GetType() == typeof(PawnRelationWorker_Child)); sibling = Array.FindIndex(blood, r => r.Worker.GetType() == typeof(PawnRelationWorker_Sibling)); var x = DefDatabase<XenotypeDef>.AllDefsListForReading; family = new ByDef<XenotypeDef, (int, ulong[])>(); for (int i = 0; i < x.Count; i++) family[x[i]].number = i;
                foreach (var a in x) { var b = family[a].with = new ulong[(x.Count + 63) / 64]; foreach (var c in x) if (a == c || !a.inheritable && !c.inheritable) { int i = family[c].number; b[i >> 6] |= 1UL << i; } } return ready = true;
            }
            catch (Exception e) when (kin.Broke(e)) { return false; }
        }
        // no chance at all? only what the game's own rules refuse for certain; everything else is worked out by the game
        static bool Out(Pawn p, ulong[] fits, float bio, float born, Pawn o, int what, bool ofBlood)
        {
            if (o.Discarded) return true; if (ofBlood)
            {
                if (fits != null) { var g = o.genes; if (g == null) return true; if (g.xenotypeName.NullOrEmpty()) { var x = QuickGenes.SpeciesOf(g); if (x != null) { int i = family[x].number; if ((fits[i >> 6] >> i & 1) == 0) return true; } } }
                // (with some mods the game looks for relatives twice. Then he may have parents already, on record or real: nobody else becomes his father, and he doesn't move into a family that has other parents)
                if (what == parent && HasRecord(p) && Record(p, o.gender) != null || what == sibling && (HasRecord(p) ? HasRecord(o) || o.GetMother() != null || o.GetFather() != null : HasRecord(o) && (p.GetMother() != null || p.GetFather() != null))) return true;
                if (what == parent) { var a = o.ageTracker; return Math.Min(a.AgeBiologicalYearsFloat, a.AgeChronologicalYearsFloat - born) < (o.gender == Gender.Male ? 14f : 16f); } if (what == child) return Math.Min(bio, born - o.ageTracker.AgeChronologicalYearsFloat) < (p.gender == Gender.Male ? 14f : 16f) || Record(o, p.gender) != null; return false;   // (nobody has two mothers)
            }
            if (bio < 14f || o.ageTracker.AgeBiologicalYearsFloat < 14f || o.story?.traits == null) return true; bool same = o.gender == p.gender, gay = o.story.traits.HasTrait(TraitDefOf.Gay); return same != gay;
        }
        // one more child of parents who are only a record: the game asks how many children the mother wants (0 to 3, decided by her number) and how old both were. Their ages are decided by their number too.
        static float Another(Pawn p, Pawn o)
        {
            float c = 1f; foreach (var g in both)
            {
                var r = Record(o, g); if (r == null) continue; float oldest = 0f; int n = 0; foreach (var k in r.References) if (k?.ageTracker != null) { n++; oldest = Math.Max(oldest, k.ageTracker.AgeChronologicalYearsFloat); } bool she = g == Gender.Female; float min = she ? 16f : 14f, usual = she ? 27f : 30f, max = she ? 45f : 50f;
                if (she) { int wants = QuickPeople.Of(QuickPeople.Mix((uint)r.ID, 3), 4); if (n >= wants) return 0f; c *= 1f - n / (float)wants; }
                float a = QuickPeople.F(QuickPeople.Mix((uint)r.ID, 5)), b = QuickPeople.F(QuickPeople.Mix((uint)r.ID, 6)), at = usual + (a + b - 1f) * (a + b < 1f ? usual - min : max - usual) + oldest - p.ageTracker.AgeChronologicalYearsFloat; if (at < min || at > max) return 0f; c *= at < usual ? (at - min) / (usual - min) : (max - at) / (max - usual);
            }
            return c * 5f;   // (in the game the parents are among the people who are drawn, a second way to one more child; measured: 9 people of 1,000 have two brothers or sisters or more)
        }
        static readonly List<Pawn> few = new List<Pawn>(); static int counted = -1, countedAt = -1, since; static ThingDef countedOf; public static void Forget() { few.Clear(); few.TrimExcess(); counted = countedAt = -1; countedOf = null; }
        static void Draw(Pawn p, List<Pawn> who, PawnRelationDef[] what, bool ofBlood, ref PawnGenerationRequest q, ref PawnGenerationRequest asked, uint number)
        {
            if (what.Length == 0) return; ulong[] fits = null; if (ofBlood && ModsConfig.BiotechActive) { if (p.genes == null) return; if (p.genes.xenotypeName.NullOrEmpty()) fits = family[QuickGenes.SpeciesOf(p.genes)].with; } float bio = p.ageTracker.AgeBiologicalYearsFloat, born = p.ageTracker.AgeChronologicalYearsFloat;
            Span<float> chance = stackalloc float[Lots]; float sum = 0f; for (int i = 0; i < Lots; i++) { var o = who[QuickPeople.Of(QuickPeople.Mix(number, (uint)i * 2), who.Count)]; int r = QuickPeople.Of(QuickPeople.Mix(number, (uint)i * 2 + 1), what.Length); lots++; float c = 0f; if (Out(p, fits, bio, born, o, r, ofBlood)) skipped++; else c = Math.Max(0f, what[r].generationChanceFactor * what[r].Worker.GenerationChance(p, o, asked)) * (r == sibling && ofBlood && HasRecord(o) ? Another(p, o) : 1f); chance[i] = sum += c; }
            float nobody = (45f + 2.7f * counted) * Lots / (who.Count * what.Length); if (sum <= 0f) return; float x = QuickPeople.F(QuickPeople.Mix(number, 200)) * (sum + nobody); if (x >= sum) return; int at = 0; while (at < Lots - 1 && chance[at] <= x) at++; what[QuickPeople.Of(QuickPeople.Mix(number, (uint)at * 2 + 1), what.Length)].Worker.CreateRelation(p, who[QuickPeople.Of(QuickPeople.Mix(number, (uint)at * 2), who.Count)], ref q);
        }
        [HarmonyPatch(typeof(PawnGenerator), "GeneratePawnRelations")]
        static class Patch_Relations
        {
            static bool Prepare() => PlaidMod.Settings.speedPeople;
            [HarmonyPriority(QuickPeople.AfterAll)] static bool Prefix(Pawn __0, ref PawnGenerationRequest __1)
            {
                if (!kin.On || PeopleCores.OnLane || !__0.RaceProps.Humanlike || !Ready()) return true; var l = PeopleKnown.Everybody(__0); if (!PeopleKnown.OnlyThese) { few.Clear(); foreach (var o in l) if (o.def == __0.def) few.Add(o); l = few; } if (l.Count == 0) return false;
                // how many of them are the player's: asked again when time has passed, or after 64 people
                int now = Find.TickManager.TicksGame; if (counted < 0 || countedAt != now || countedOf != __0.def || ++since >= 64) { counted = 0; foreach (var o in l) if (o.Faction != null && o.Faction.IsPlayer) counted++; countedAt = now; countedOf = __0.def; since = 0; }
                try { var asked = __1; uint number = QuickPeople.Number(); Draw(__0, l, blood, true, ref __1, ref asked, number); if (__0.kindDef.generateInitialNonFamilyRelations) Draw(__0, l, love, false, ref __1, ref asked, QuickPeople.Mix(number, 999)); kin.done++; return false; } catch (Exception e) when (kin.Broke(e)) { return false; }
            }
        }

        // ---------------------------------------------------------------- parents as a record
        static readonly AccessTools.FieldRef<Pawn_RelationsTracker, List<VirtualPawnRelation>> kept = AccessTools.FieldRefAccess<Pawn_RelationsTracker, List<VirtualPawnRelation>>("virtualRelations"); static readonly AccessTools.FieldRef<RelationshipRecords, Dictionary<int, RelationshipRecord>> all = AccessTools.FieldRefAccess<RelationshipRecords, Dictionary<int, RelationshipRecord>>("records");
        static RelationshipRecord Record(Pawn p, Gender g) { if (p.relations == null) return null; var l = kept(p.relations); for (int i = 0; i < l.Count; i++) if (l[i].def == PawnRelationDefOf.Parent && l[i].record.Gender == g) return l[i].record; return null; }
        static void Hang(Pawn p, RelationshipRecord r) { kept(p.relations).Add(new VirtualPawnRelation(PawnRelationDefOf.Parent, r, Find.TickManager.TicksGame)); r.AddReference(p); }
        static bool Mine(Pawn p) => p.Faction != null && p.Faction.IsPlayer;
        [HarmonyPatch(typeof(PawnRelationWorker_Sibling), "CreateRelation")]
        static class Patch_Sibling
        {
            static bool Prepare() => PlaidMod.Settings.speedPeople;
            [HarmonyPriority(QuickPeople.AfterAll)] static bool Prefix(Pawn __0, Pawn __1, ref PawnGenerationRequest __2)
            {
                if (!parents.On || Find.RelationshipRecords == null || Mine(__0) || Mine(__1) || __2.Context == PawnGenerationContext.PlayerStarter || __0.relations == null || __1.relations == null) return true;
                foreach (var g in both)
                {
                    // new parents take the place of the ones he had, as in the game
                    var old = Record(__0, g); if (old != null) { __0.relations.RemoveRelation(old); old.RemoveReference(__0); }
                    var real = g == Gender.Female ? __1.GetMother() : __1.GetFather(); if (real != null) { if (g == Gender.Female) __0.SetMother(real); else __0.SetFather(real); continue; }
                    var r = Record(__1, g); if (r == null) { r = new RelationshipRecord(Find.UniqueIDsManager.GetNextThingID(), g, (__1.Name as NameTriple)?.Last ?? ""); all(Find.RelationshipRecords)[r.ID] = r; Hang(__1, r); records++; } if (g == Gender.Female) __0.SetMother(null); else __0.SetFather(null); Hang(__0, r);
                }
                parents.done++; return false;
            }
        }
        static readonly Gender[] both = { Gender.Female, Gender.Male };
        delegate Pawn ParentFor(Pawn one, Pawn two, Gender g, PawnGenerationRequest q, bool spouses); static readonly ParentFor make = AccessTools.MethodDelegate<ParentFor>(AccessTools.Method(typeof(PawnRelationWorker_Sibling), "GenerateParent"));
        // somebody joins the player's people: his parents may come by one day, so they are made now
        [HarmonyPatch(typeof(Pawn), nameof(Pawn.SetFaction))]
        static class Patch_Joined { static bool Prepare() => PlaidMod.Settings.speedPeople; static void Postfix(Pawn __instance) { if (Current.ProgramState == ProgramState.Playing && Mine(__instance) && __instance.relations != null && kept(__instance.relations).Count > 0) try { Grow(__instance); } catch (Exception e) { Log.Warning("[Gone to Plaid] Making the parents of somebody who joined: " + e); } } }
        internal static void Grow(Pawn p)
        {
            Rand.PushState(Gen.HashCombineInt(p.thingIDNumber, 77)); try { GrowNow(p); } finally { Rand.PopState(); }   // (the game's own dice go on as if nothing had happened)
        }
        static void GrowNow(Pawn p)
        {
            Pawn mother = null, father = null; foreach (var g in both)
            {
                var r = Record(p, g); if (r == null) continue; if ((g == Gender.Female ? p.GetMother() : p.GetFather()) != null) { p.relations.RemoveRelation(r); continue; } var kids = r.References.Where(x => x != null && !x.Discarded && x.relations != null).ToList(); Pawn other = null; foreach (var x in kids) if (x != p && (other == null || x.ageTracker.AgeChronologicalTicks > other.ageTracker.AgeChronologicalTicks)) other = x;   // (the oldest: his parents have to be older than all of them)
                if (other == null) continue; var made = make(p, other, g, new PawnGenerationRequest(p.kindDef, p.Faction, PawnGenerationContext.NonPlayer), true); if (made == null) continue;
                foreach (var k in kids) { k.relations.RemoveRelation(r); if (g == Gender.Female) { if (k.GetMother() == null) k.SetMother(made); } else if (k.GetFather() == null) k.SetFather(made); } all(Find.RelationshipRecords).Remove(r.ID); grown++; if (g == Gender.Female) mother = made; else father = made;
            }
            if (mother != null && father != null && !mother.story.traits.HasTrait(TraitDefOf.Gay) && !father.story.traits.HasTrait(TraitDefOf.Gay)) father.relations.AddDirectRelation(PawnRelationDefOf.Spouse, mother);
        }
    }

    // ================================================================ once instead of again and again
    // While a person is put together the game brings him up to date after every single change: which needs he has (7 times), whether he is still alive and awake (3 times), his picture (9 times, though nobody has seen him yet). Here it is noted that something changed, and done once when it is needed.
    public static class Once
    {
        internal sealed class Work { public Pawn p; public bool picture, needs, state, holdState; public Work outer; } [ThreadStatic] static Work now; static long people, pictures, needs, states, quick; public static void Zero() => people = pictures = needs = states = quick = 0;
        public static string Report() => people == 0 ? "" : $"put off until the end for {people:N0}: pictures {pictures:N0}, needs {needs:N0}, alive and awake {states:N0} times, no scar that kills {quick:N0}";
        static bool Prepare() => PlaidMod.Settings.speedPeople; static bool On => !QuickPeople.Off && PlaidMod.Settings.speedPeople;
        static bool Made(Pawn p) { var w = now; return w != null && p != null && ReferenceEquals(w.p, p); }

        [HarmonyPatch(typeof(PawnGenerator), "TryGenerateNewPawnInternal")]
        static class Patch_Whole
        {
            static bool Prepare() => Once.Prepare();
            static void Prefix(ref PawnGenerationRequest __0, out Work __state) { __state = null; if (!On || __0.ForceDead || __0.KindDef?.RaceProps == null || !__0.KindDef.RaceProps.Humanlike) return; __state = now = new Work { outer = now }; }
            static void Finalizer(Pawn __result, Work __state) { if (__state == null) return; now = __state.outer; var p = __state.p; if (p == null || __result == null || !ReferenceEquals(p, __result)) return; people++; if (__state.state) p.health.CheckForStateChange(null, null); if (__state.needs) p.needs?.AddOrRemoveNeedsAsAppropriate(); if (__state.picture) p.Drawer.renderer.SetAllGraphicsDirty(); }
        }
        // (an animal made in between, or a parent, has his own)
        [HarmonyPatch(typeof(PawnComponentsUtility), nameof(PawnComponentsUtility.CreateInitialComponents))]
        static class Patch_Begin { static bool Prepare() => Once.Prepare(); static void Postfix(Pawn __0) { var w = now; if (w != null && w.p == null && __0.RaceProps.Humanlike) w.p = __0; } }

        static readonly AccessTools.FieldRef<PawnRenderer, Pawn> drawn = AccessTools.FieldRefAccess<PawnRenderer, Pawn>("pawn"); static readonly AccessTools.FieldRef<Pawn_NeedsTracker, Pawn> needy = AccessTools.FieldRefAccess<Pawn_NeedsTracker, Pawn>("pawn"); static readonly AccessTools.FieldRef<Pawn_HealthTracker, Pawn> ill = AccessTools.FieldRefAccess<Pawn_HealthTracker, Pawn>("pawn");
        [HarmonyPatch(typeof(PawnRenderer), nameof(PawnRenderer.SetAllGraphicsDirty))]
        static class Patch_Picture { static bool Prepare() => Once.Prepare(); static bool Prefix(PawnRenderer __instance) { if (now == null || !Made(drawn(__instance))) return true; now.picture = true; pictures++; return false; } }
        [HarmonyPatch(typeof(PortraitsCache), nameof(PortraitsCache.SetDirty))]
        static class Patch_Portrait { static bool Prepare() => Once.Prepare(); static bool Prefix(Pawn __0) => now == null || !Made(__0); }
        [HarmonyPatch(typeof(GlobalTextureAtlasManager), nameof(GlobalTextureAtlasManager.TryMarkPawnFrameSetDirty))]
        static class Patch_Atlas { static bool Prepare() => Once.Prepare(); static bool Prefix(Pawn __0, ref bool __result) { if (now == null || !Made(__0)) return true; __result = false; return false; } }
        [HarmonyPatch(typeof(Pawn_NeedsTracker), nameof(Pawn_NeedsTracker.AddOrRemoveNeedsAsAppropriate))]
        static class Patch_Needs { static bool Prepare() => Once.Prepare(); static bool Prefix(Pawn_NeedsTracker __instance) { if (now == null || !Made(needy(__instance))) return true; now.needs = true; needs++; return false; } }

        // Alive and awake: put off while old injuries, implants and addictions are given, asked once before the game wants to know. Only for requests where somebody dead or down is thrown away in any case.
        [HarmonyPatch(typeof(PawnGenerator), "GenerateInitialHediffs")]
        static class Patch_Health { static bool Prepare() => Once.Prepare(); static void Prefix(Pawn __0, ref PawnGenerationRequest __1) { var w = now; if (w == null || !Made(__0)) return; w.holdState = !__1.AllowDead && !__1.AllowDowned && !__1.ForceDead && !__1.AllowedDevelopmentalStages.Newborn() && !__1.AllowedDevelopmentalStages.Baby() && __0.mechanitor == null; } static void Finalizer(Pawn __0) { var w = now; if (w != null && Made(__0)) Ask(w); } }
        [HarmonyPatch(typeof(PawnGenerator), "AddRequiredScars")]
        static class Patch_Asked { static bool Prepare() => Once.Prepare(); static void Prefix(Pawn __0) { var w = now; if (w != null && Made(__0)) Ask(w); } }
        // (begins again when the game has wiped everything and tries another time)
        [HarmonyPatch(typeof(Pawn_HealthTracker), nameof(Pawn_HealthTracker.Reset))]
        static class Patch_Again { static bool Prepare() => Once.Prepare(); static void Postfix(Pawn_HealthTracker __instance) { var w = now; if (w != null && Made(ill(__instance))) w.state = false; } }
        static void Ask(Work w) { w.holdState = false; if (!w.state) return; w.state = false; w.p.health.CheckForStateChange(null, null); }
        [HarmonyPatch(typeof(Pawn_HealthTracker), nameof(Pawn_HealthTracker.CheckForStateChange))]
        static class Patch_State { static bool Prepare() => Once.Prepare(); static bool Prefix(Pawn_HealthTracker __instance, Hediff __1) { var w = now; if (w == null || !w.holdState || !Made(ill(__instance))) return true; if (__1 != null && (__1.def.blocksSleeping || (__1.CurStage?.disabledWorkTags ?? WorkTags.None) != WorkTags.None)) return true; w.state = true; states++; return false; } }
        // Would this scar kill him? Not if at least half of the part is left and all injuries together are far from too much. Everything else is worked out by the game.
        static readonly Func<Pawn_HealthTracker, float> tooMuch = AccessTools.MethodDelegate<Func<Pawn_HealthTracker, float>>(AccessTools.PropertyGetter(typeof(Pawn_HealthTracker), "LethalDamageThreshold"));
        [HarmonyPatch(typeof(Pawn_HealthTracker), nameof(Pawn_HealthTracker.WouldDieAfterAddingHediff), new[] { typeof(Hediff) })]
        static class Patch_Scar
        {
            static bool Prepare() => Once.Prepare();
            static bool Prefix(Pawn_HealthTracker __instance, Hediff __0, ref bool __result)
            {
                if (now == null || !(__0 is Hediff_Injury) || __0.Part == null || __instance.Dead) return true; var p = ill(__instance); if (!Made(p)) return true; float most = __0.Part.def.GetMaxHealth(p); if (__instance.hediffSet.GetPartHealth(__0.Part) - __0.Severity < most * 0.5f) return true;
                float all = __0.Severity; var l = __instance.hediffSet.hediffs; for (int i = 0; i < l.Count; i++) if (l[i] is Hediff_Injury) all += l[i].Severity; if (all > tooMuch(__instance) * 0.5f) return true; __result = false; quick++; return false;
            }
        }
    }
}
