using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using HarmonyLib;
using RimWorld;
using Verse;

namespace GoneToPlaid
{
    // ================================================================ weapons
    // For each kind of person, with his beliefs and his species, the weapons he may have in all materials, sorted by price with the chances added up. What he can pay is a place in that list, and one die picks.
    static class QuickWeapons
    {
        sealed class Part { public int from, n; public bool ranged; public float allow = 1f; public int hash; } sealed class Row { public Part[] part; public float[] price, sum; public ThingStuffPair[] pair; }      // (the weapons themselves: other mods put the game's list in another order)
        static readonly ConcurrentDictionary<(PawnKindDef, Ideo, XenotypeDef, ThingDef), Row> rows = new ConcurrentDictionary<(PawnKindDef, Ideo, XenotypeDef, ThingDef), Row>(); static readonly AccessTools.FieldRef<List<ThingStuffPair>> allPairs = AccessTools.StaticFieldRefAccess<List<ThingStuffPair>>(AccessTools.Field(typeof(PawnWeaponGenerator), "allWeaponPairs"));
        static readonly Func<Pawn, ThingStuffPair, float> odds = AccessTools.MethodDelegate<Func<Pawn, ThingStuffPair, float>>(AccessTools.Method(typeof(PawnWeaponGenerator), "GetCommonality")); internal static readonly Action<Thing, Pawn> finish = AccessTools.MethodDelegate<Action<Thing, Pawn>>(AccessTools.Method(typeof(PawnGenerator), "PostProcessGeneratedGear")); public static void Forget() => rows.Clear();
        static Row Make(Pawn p)
        {
            var all = allPairs(); var k = p.kindDef; var by = new Dictionary<(bool, ThingDef), List<int>>(); for (int i = 0; i < all.Count; i++) { var w = all[i]; if (!k.weaponTags.Any(t => w.thing.weaponTags.Contains(t)) || k.weaponStuffOverride != null && w.stuff != k.weaponStuffOverride || w.stuff != null && !w.stuff.stuffProps.allowedInStuffGeneration || odds(p, w) <= 0f || !ModCompat.MayHold(w.thing, p.def)) continue; var key = (w.thing.IsRangedWeapon, w.thing.generateAllowChance < 1f ? w.thing : null); if (!by.TryGetValue(key, out var l)) by[key] = l = new List<int>(); l.Add(i); }
            var P = new List<float>(); var S = new List<float>(); var I = new List<int>(); var parts = new List<Part>(); foreach (var b in by) { var q = new Part { from = P.Count, ranged = b.Key.Item1 }; if (b.Key.Item2 != null) { q.allow = b.Key.Item2.generateAllowChance; q.hash = b.Key.Item2.shortHash; } float s = 0f; foreach (int i in b.Value.OrderBy(i => all[i].Price)) { P.Add(all[i].Price); S.Add(s += odds(p, all[i])); I.Add(i); } q.n = P.Count - q.from; parts.Add(q); }
            return new Row { part = parts.ToArray(), price = P.ToArray(), sum = S.ToArray(), pair = I.Select(i => all[i]).ToArray() };
        }
        static bool Pick(Pawn p, uint number, out ThingStuffPair w)
        {
            w = default; var k = p.kindDef; if (k.weaponTags == null || k.weaponTags.Count == 0 || !p.RaceProps.ToolUser || !p.health.capacities.CapableOf(PawnCapacityDefOf.Manipulation)) return false; var off = p.CombinedDisabledWorkTags; if ((off & WorkTags.Violent) != 0) return false; var r = QuickPeople.Table(rows, (k, p.Ideo, p.genes?.Xenotype, p.def), () => Make(p));
            float money = k.weaponMoney.min + (k.weaponMoney.max - k.weaponMoney.min) * QuickPeople.F(QuickPeople.Mix(number, 0)); bool shoot = (off & WorkTags.Shooting) == 0; float sum = 0f; int m = r.part.Length; Span<float> to = m <= 64 ? stackalloc float[m] : new float[m]; Span<int> cnt = m <= 64 ? stackalloc int[m] : new int[m];
            for (int i = 0; i < m; i++) { var q = r.part[i]; to[i] = sum; if (q.ranged && !shoot || q.allow < 1f && !Rand.ChanceSeeded(q.allow, p.thingIDNumber ^ q.hash ^ 28554824)) continue; int c = cnt[i] = QuickPeople.Upto(r.price, q.from, q.n, money); if (c > 0) sum += r.sum[q.from + c - 1]; to[i] = sum; } if (sum <= 0f) return false;
            float x = QuickPeople.F(QuickPeople.Mix(number, 1)) * sum; int last = -1; for (int i = 0; i < m; i++) if (cnt[i] > 0) { last = i; if (x < to[i]) break; } { if (last > 0) x -= to[last - 1]; var q = r.part[last]; w = r.pair[q.from + Math.Min(QuickPeople.Upto(r.sum, q.from, q.n, x), cnt[last] - 1)]; return true; }
        }
        // (as PawnWeaponGenerator.TryGenerateWeaponFor)
        public static void Give(Pawn p, ref PawnGenerationRequest q, uint number)
        {
            if (!Pick(p, number, out var w)) return; p.equipment.DestroyAllEquipment(); var t = (ThingWithComps)ThingMaker.MakeThing(w.thing, w.stuff); finish(t, p); var e = t.TryGetComp<CompEquippable>(); if (e != null) { if (p.kindDef.weaponStyleDef != null) e.parent.StyleDef = p.kindDef.weaponStyleDef; else if (p.Ideo != null) e.parent.StyleDef = p.Ideo.GetStyleFor(t.def); }
            float code = q.BiocodeWeaponChance > 0f ? q.BiocodeWeaponChance : p.kindDef.biocodeWeaponChance; if (Rand.Value < code) t.TryGetComp<CompBiocodable>()?.CodeFor(p); p.equipment.AddEquipment(t);
        }
    }

    // ================================================================ implants
    // The game looks through all 1,811 things for each implant, then through 190 operations for the one that puts it in, and then asks for each part of the body. Here: a list by price for each kind of person, the operations of each implant, and the body as one number of 64 bits:
    // a new arm needs the part it hangs on, what goes inside needs the part itself, and neither goes below something artificial.
    static class QuickImplants
    {
        sealed class Row { public ThingDef[] thing; public float[] price; public float[][] sum = new float[2][]; } sealed class Op { public RecipeDef r; public ulong on; public int way; } sealed class Body { public ulong[] below, children; public BodyPartRecord[] part; }
        static readonly ConcurrentDictionary<PawnKindDef, Row> rows = new ConcurrentDictionary<PawnKindDef, Row>(); static readonly ConcurrentDictionary<(ThingDef, ThingDef), Op[]> ops = new ConcurrentDictionary<(ThingDef, ThingDef), Op[]>(); static readonly ConcurrentDictionary<BodyDef, Body> bodies = new ConcurrentDictionary<BodyDef, Body>(); static readonly List<Thing> nothing = new List<Thing>(); static readonly Body tooLarge = new Body();
        static readonly Action<Pawn, ThingDef> game = AccessTools.MethodDelegate<Action<Pawn, ThingDef>>(AccessTools.Method(typeof(PawnTechHediffsGenerator), "InstallPart"));
        static Row RowOf(PawnKindDef k) => QuickPeople.Table(rows, k, () => { var l = DefDatabase<ThingDef>.AllDefsListForReading.Where(x => x.isTechHediff && x.techHediffsTags != null && k.techHediffsTags.Any(t => x.techHediffsTags.Contains(t)) && !(k.techHediffsDisallowTags != null && k.techHediffsDisallowTags.Any(t => x.techHediffsTags.Contains(t)))).OrderBy(x => x.BaseMarketValue).ToArray(); var r = new Row { thing = l, price = l.Select(x => x.BaseMarketValue).ToArray() }; for (int v = 0; v < 2; v++) { float s = 0f; r.sum[v] = l.Select(x => s += v == 1 && x.violentTechHediff ? 0f : x.BaseMarketValue).ToArray(); } return r; });
        // (as PawnTechHediffsGenerator.GenerateTechHediffsFor)
        public static void Give(Pawn p, uint number)
        {
            var k = p.kindDef; float money = k.techHediffsMoney.min + (k.techHediffsMoney.max - k.techHediffsMoney.min) * QuickPeople.F(QuickPeople.Mix(number, 0)); int most = k.techHediffsMaxAmount; if (k.techHediffsRequired != null) foreach (var d in k.techHediffsRequired) { money -= d.BaseMarketValue; most--; Install(p, d, QuickPeople.Mix(number, 700u + (uint)most)); }
            if (k.techHediffsTags == null || k.techHediffsChance <= 0f) return; Row r = null; float[] s = null; Span<int> had = stackalloc int[8]; int n = 0;
            for (int i = 0; i < most; i++)
            {
                if (QuickPeople.F(QuickPeople.Mix(number, 10u + (uint)i)) > k.techHediffsChance) continue; if (r == null) { r = RowOf(k); s = r.sum[p.WorkTagIsDisabled(WorkTags.Violent) ? 1 : 0]; } int c = QuickPeople.Upto(r.price, 0, r.price.Length, money); if (c == 0 || s[c - 1] <= 0f) continue;
                int at = -1; for (uint t = 0; t < 60; t++) { int a = Math.Min(QuickPeople.Upto(s, 0, c, QuickPeople.F(QuickPeople.Mix(number, 100u + (uint)i * 64 + t)) * s[c - 1]), c - 1); bool twice = false; for (int j = 0; j < n; j++) twice |= had[j] == a; if (!twice) { at = a; break; } } if (at < 0) continue; if (n < 8) had[n++] = at; money -= r.price[at]; Install(p, r.thing[at], QuickPeople.Mix(number, 600u + (uint)i));
            }
        }
        static Body BodyOf(BodyDef b) => QuickPeople.Table(bodies, b, () => { var l = b.AllParts; if (l.Count > 64) return tooLarge; var x = new Body { part = l.ToArray(), below = new ulong[l.Count], children = new ulong[l.Count] }; for (int i = 0; i < l.Count; i++) { if (l[i].parent != null) x.children[l[i].parent.Index] |= 1UL << i; for (var q = l[i]; q != null; q = q.parent) x.below[q.Index] |= 1UL << i; } return x; });
        static Op[] Ops(Pawn p, ThingDef d) => QuickPeople.Table(ops, (p.def, d), () =>
        {
            var b = BodyOf(p.RaceProps.body); return DefDatabase<RecipeDef>.AllDefsListForReading.Where(r => r.IsIngredient(d) && p.def.AllRecipes.Contains(r)).Select(r =>
            {
                ulong on = 0; if (b.part != null && r.targetsBodyPart) for (int i = 0; i < b.part.Length; i++) if (r.appliedOnFixedBodyParts.Contains(b.part[i].def) || r.appliedOnFixedBodyPartGroups != null && r.appliedOnFixedBodyPartGroups.Any(g => b.part[i].groups != null && b.part[i].groups.Contains(g))) on |= 1UL << i;
                return new Op { r = r, on = on, way = b.part == null ? 0 : r.workerClass == typeof(Recipe_InstallArtificialBodyPart) ? 1 : r.workerClass == typeof(Recipe_InstallImplant) ? 2 : 0 };
            }).ToArray();
        });
        internal static ulong Where(Pawn p, RecipeDef r, ulong on, int way)
        {
            var b = BodyOf(p.RaceProps.body); ulong gone = 0, under = 0, art = 0, same = 0, orphan = 0, other = 0; foreach (var h in p.health.hediffSet.hediffs)
            {
                var q = h.Part; if (q == null) continue; ulong bit = 1UL << q.Index; if (h is Hediff_MissingPart) { gone |= bit; orphan |= b.children[q.Index]; } else if (h is Hediff_AddedPart) { art |= bit; under |= b.below[q.Index]; }
                if (way == 2 && (h.def == r.addsHediff || !r.CompatibleWithHediff(h.def))) same |= bit; if (way == 1 && (r.addsHediff.hediffClass.IsAssignableFrom(h.GetType()) || h.GetType().IsAssignableFrom(r.addsHediff.hediffClass))) { if (h.def == r.addsHediff) same |= bit; else other |= bit; }
            }
            return way == 1 ? on & ~orphan & ~(under & ~art) & ~(same & ~other) : on & ~gone & ~under & ~same;
        }
        static void Install(Pawn p, ThingDef d, uint number)
        {
            var o = Ops(p, d); if (o.Length == 0 || ModCompat.Module(d)) { game(p, d); return; } var x = o[QuickPeople.Of(QuickPeople.Mix(number, 0), o.Length)]; if (!x.r.targetsBodyPart) { x.r.Worker.ApplyOnPawn(p, null, null, nothing, null); return; }
            BodyPartRecord part = null; if (x.way == 0 || ModCompat.AskAboutParts(p)) { var l = x.r.Worker.GetPartsToApplyOn(p, x.r).ToList(); if (l.Count > 0) part = l[QuickPeople.Of(QuickPeople.Mix(number, 1), l.Count)]; } else { ulong m = Where(p, x.r, x.on, x.way); int n = BitOperations.PopCount(m); if (n > 0) part = BodyOf(p.RaceProps.body).part[QuickPeople.Nth(m, QuickPeople.Of(QuickPeople.Mix(number, 1), n))]; }
            if (part != null) x.r.Worker.ApplyOnPawn(p, part, null, nothing, null); else if (d.GetCompProperties<CompProperties_UseEffectInstallImplant>() != null) game(p, d);
        }
    }

    // ================================================================ drugs for a fight: the short list for each level of technology (two of them in the game), instead of looking through all things
    static class QuickDrugs
    {
        static readonly ConcurrentDictionary<TechLevel, ThingDef[]> lists = new ConcurrentDictionary<TechLevel, ThingDef[]>();
        public static void Give(Pawn p, uint number)
        {
            var k = p.kindDef; if (QuickPeople.F(QuickPeople.Mix(number, 0)) >= k.combatEnhancingDrugsChance || p.IsTeetotaler()) return; var has = p.inventory.innerContainer; for (int i = 0; i < has.Count; i++) { var c = has[i].TryGetComp<CompDrug>(); if (c != null && c.Props.isCombatEnhancingDrug) return; }
            int n = k.combatEnhancingDrugsCount.min + QuickPeople.Of(QuickPeople.Mix(number, 1), k.combatEnhancingDrugsCount.max - k.combatEnhancingDrugsCount.min + 1); if (n <= 0) return; var tech = p.Faction == null ? (TechLevel)255 : p.Faction.def.techLevel; var l = QuickPeople.Table(lists, tech, () => DefDatabase<ThingDef>.AllDefsListForReading.Where(d => d.category == ThingCategory.Item && d.techLevel <= tech && d.GetCompProperties<CompProperties_Drug>()?.isCombatEnhancingDrug == true).ToArray());
            if (l.Length == 0) return; for (int i = 0; i < n; i++) has.TryAdd(ThingMaker.MakeThing(l[QuickPeople.Of(QuickPeople.Mix(number, 2u + (uint)i), l.Length)]), true);
        }
    }

    // ================================================================ clothes
    // The game puts a whole outfit together, looks at it, and throws it away when it isn't decent, warm or dear enough: 8 times in mild weather, 35 in the cold, each time going through every garment in every material.
    // Here everything about an outfit comes from one number: how many garments (each one is the last with 10%), the quality and condition of each, and the order in which he goes shopping: shirts, trousers, coats and armor, hats, vests and belts, in any order. In each he takes one garment he can pay,
    // the worn price is taken off (a good one costs more, a worn one less), and whatever can't be worn with it is gone from his list. What is left of the money is lost, as in the game.
    // The lists are made once for each kind of person: garments that take the same place are one entry, sorted by price with the chances added up.
    // The rules of the game for decency, for money that isn't spent, and for warmth are the same. Somebody who would freeze gets warm clothes for free, by the game's own function. Naked kinds, poisoned land and space are left to the game (with the outfits from Wardrobe).
    static class QuickClothes
    {
        sealed class Entry { public int tier, from, n; public bool hat; public float allow = 1f; public uint hash; public int covers; public ThingDef sample; public ulong[] apart; public ulong apartNeed; public List<int> pairs = new List<int>(); public List<float> part = new List<float>(); }
        sealed class Row { public Entry[] e, need; public (int from, int to, float skip)[] rule; public int words; public ulong[] tiers, all, hats; public int[] chancy; public float[] price, sum; public int[] pair; public float hpLo, hpHi; public int q, qMin, qMax; public bool torso, legs, endless, leave; }
        struct Picked { public int pair, quality; public float health; }
        static readonly ConcurrentDictionary<(PawnKindDef, FactionDef, Gender, DevelopmentalStage, ThingDef), Row> rows = new ConcurrentDictionary<(PawnKindDef, FactionDef, Gender, DevelopmentalStage, ThingDef), Row>(); static Wardrobe.Table of; static float[] cold, heat;
        static readonly Func<SpecificApparelRequirement, ThingDef, bool> handles = AccessTools.MethodDelegate<Func<SpecificApparelRequirement, ThingDef, bool>>(AccessTools.Method(typeof(PawnApparelGenerator), "ApparelRequirementHandlesThing"));
        static string Places(ThingDef d, BodyDef body) => string.Join(";", d.apparel.layers.Select(l => l.defName).OrderBy(x => x)) + "|" + string.Join(";", d.apparel.GetInterferingBodyPartGroups(body).Select(g => g.defName).OrderBy(x => x));
        static bool Clash(ThingDef a, ThingDef b, BodyDef body) { foreach (var l in a.apparel.layers) if (b.apparel.layers.Contains(l)) { var g = b.apparel.GetInterferingBodyPartGroups(body); foreach (var x in a.apparel.GetInterferingBodyPartGroups(body)) if (g.Contains(x)) return true; } return false; }
        // 0 shirts, 1 trousers, 2 coats and armor, 3 head and eyes, 4 vests, belts and the rest
        static int Tier(ThingDef d) { var a = d.apparel; bool torso = a.bodyPartGroups.Contains(BodyPartGroupDefOf.Torso), legs = a.bodyPartGroups.Contains(BodyPartGroupDefOf.Legs); if (a.layers.Contains(ApparelLayerDefOf.OnSkin) && torso) return 0; if (legs && !torso) return 1; if (a.layers.Contains(ApparelLayerDefOf.Shell) && torso && a.bodyPartGroups.Count != 1) return 2; if (a.layers.Contains(ApparelLayerDefOf.Overhead) || a.layers.Contains(ApparelLayerDefOf.EyeCover)) return 3; return 4; }
        // 1 torso, 2 legs, 4 a shirt, 8 a coat
        static int Covers(ThingDef d) { var a = d.apparel; bool t = a.bodyPartGroups.Contains(BodyPartGroupDefOf.Torso), l = a.bodyPartGroups.Contains(BodyPartGroupDefOf.Legs) && !a.legsNakedUnlessCoveredBySomethingElse; return (t ? 1 : 0) | (l ? 2 : 0) | (t && a.layers.Contains(ApparelLayerDefOf.OnSkin) ? 4 : 0) | (t && (a.layers.Contains(ApparelLayerDefOf.Shell) || a.layers.Contains(ApparelLayerDefOf.Middle)) ? 8 : 0); }

        static Row Make(Wardrobe.Table t, Pawn p)
        {
            var k = p.kindDef; var body = p.RaceProps.body; var r = new Row { hpLo = k.gearHealthRange.min, hpHi = k.gearHealthRange.max, q = (int)k.itemQuality, qMin = (int)k.minApparelQuality, qMax = (int)k.maxApparelQuality, endless = k.apparelMoney.min >= 9999999f }; if (k.forceNormalGearQuality) r.q = r.qMin = r.qMax = (int)QualityCategory.Normal;
            var fits = Wardrobe.Fits(t, p); var stuff = Wardrobe.Stuff(t, p); bool Has(ulong[] b, int i) => (b[i >> 6] >> i & 1) != 0; var by = new Dictionary<string, Entry>(); var need = new List<Entry>(); Entry Fresh(ThingDef d) => new Entry { tier = Tier(d), sample = d, covers = Covers(d), hat = Wardrobe.headgear(d) };
            for (int i = 0; i < t.n; i++) { if (t.weight[i] <= 0f || !Has(fits, i) || !Has(stuff, i)) continue; var d = t.thing[i]; bool chance = d.generateAllowChance < 1f && !k.ignoreApparelAllowChance; string key = Places(d, body) + "|" + Covers(d) + (chance ? d.defName : ""); if (!by.TryGetValue(key, out var e)) { by[key] = e = Fresh(d); if (chance) { e.allow = d.generateAllowChance; e.hash = (uint)(d.shortHash ^ 64128343); } } e.pairs.Add(i); }
            // what he has to wear: one row for each rule, with the chance that nothing of it comes up
            var rules = new List<(int, int, float)>(); void Rule(Func<ThingDef, float> asks) { int from = need.Count; var mine = new Dictionary<string, Entry>(); double none = 1; for (int i = 0; i < t.n; i++) { var d = t.thing[i]; if (t.weight[i] <= 0f || !Has(stuff, i) || !d.apparel.PawnCanWear(p, false)) continue; float f = asks(d); if (f <= 0f) continue; none *= 1 - Math.Min(1f, f); string key = Places(d, body) + "|" + Covers(d); if (!mine.TryGetValue(key, out var e)) { mine[key] = e = Fresh(d); need.Add(e); } e.pairs.Add(i); e.part.Add(f); } rules.Add((from, need.Count, (float)none)); }
            if (k.specificApparelRequirements != null) foreach (var q in k.specificApparelRequirements) if (!q.RequiredTag.NullOrEmpty() || !q.AlternateTagChoices.NullOrEmpty()) Rule(d => !handles(q, d) ? 0f : !q.RequiredTag.NullOrEmpty() && d.apparel.tags.Contains(q.RequiredTag) ? 1f : q.AlternateTagChoices.NullOrEmpty() ? 0f : 1f - q.AlternateTagChoices.Where(c => d.apparel.tags.Contains(c.tag)).Aggregate(1f, (a, c) => a * (1f - c.chance)));
            if (k.apparelRequired != null) foreach (var d in k.apparelRequired) Rule(x => x == d ? 1f : 0f); r.rule = rules.ToArray(); r.e = by.Values.ToArray(); r.need = need.ToArray(); if (r.need.Length > 64) r.leave = true;
            r.words = Math.Max(1, (r.e.Length + 63) / 64); r.tiers = new ulong[5 * r.words]; r.all = new ulong[r.words]; r.hats = new ulong[r.words]; var P = new List<float>(); var S = new List<float>(); var I = new List<int>();
            foreach (var e in r.e.Concat(r.need)) { e.from = P.Count; float s = 0f; foreach (int o in Enumerable.Range(0, e.pairs.Count).OrderBy(o => t.price[e.pairs[o]])) { int i = e.pairs[o]; P.Add(t.price[i]); S.Add(s += t.weight[i] * (e.part.Count > 0 ? e.part[o] : 1f)); I.Add(i); } e.n = P.Count - e.from; e.apart = new ulong[r.words]; for (int j = 0; j < r.e.Length; j++) if (Clash(e.sample, r.e[j].sample, body)) e.apart[j >> 6] |= 1UL << j; for (int j = 0; j < Math.Min(64, r.need.Length); j++) if (Clash(e.sample, r.need[j].sample, body)) e.apartNeed |= 1UL << j; }
            for (int j = 0; j < r.e.Length; j++) { r.tiers[r.e[j].tier * r.words + (j >> 6)] |= 1UL << j; r.all[j >> 6] |= 1UL << j; if (r.e[j].hat) r.hats[j >> 6] |= 1UL << j; } r.chancy = Enumerable.Range(0, r.e.Length).Where(j => r.e[j].allow < 1f).ToArray(); r.price = P.ToArray(); r.sum = S.ToArray(); r.pair = I.ToArray(); int can = r.e.Concat(r.need).Aggregate(0, (a, e) => a | e.covers); r.torso = (can & 1) != 0; r.legs = (can & 2) != 0; return r;
        }

        static readonly Vector256<uint> first = Vector256.Create(0u, 1, 2, 3, 4, 5, 6, 7), second = Vector256.Create(8u, 9, 10, 11, 12, 13, 14, 15);
        // what quality does to the price (times this, but no more than this on top), and how many garments: the chance that he goes on after 1, 2, 3 ...
        static readonly Vector256<float> worth = Vector256.Create(0.5f, 0.75f, 1f, 1.25f, 1.5f, 2.5f, 5f, 5f), gain = Vector256.Create(1e9f, 1e9f, 1e9f, 500f, 1000f, 2000f, 3000f, 3000f), stay = Vector256.Create(0.9f, 0.81f, 0.729f, 0.6561f, 0.59049f, 0.531441f, 0.4782969f, 0.43046721f);
        [MethodImpl(MethodImplOptions.AggressiveInlining)] static int Upto(ref float p, int n, float limit) { int lo = 0; while (n > 0) { int h = n >> 1; if (Unsafe.Add(ref p, lo + h) <= limit) { lo += h + 1; n -= h + 1; } else n = h; } return lo; }
        const int WarmTries = 10;

        static int Dress(Row r, bool woman, uint number, float budget, bool hats, bool naked, NeededWarmth want, float outside, float lowest, float highest, int garmentSeed, Span<Picked> got)
        {
            int W = r.words; Span<ulong> may = stackalloc ulong[W], open = stackalloc ulong[W]; for (int w = 0; w < W; w++) may[w] = hats ? r.all[w] : r.all[w] & ~r.hats[w]; foreach (int j in r.chancy) if (!Rand.ChanceSeeded(r.e[j].allow, garmentSeed ^ (int)r.e[j].hash)) may[j >> 6] &= ~(1UL << j);
            Span<float> q = stackalloc float[8], h = stackalloc float[8], g = stackalloc float[8], die = stackalloc float[8], hp = stackalloc float[8], total = stackalloc float[64]; Span<int> lvl = stackalloc int[8], which = stackalloc int[64], path = stackalloc int[5]; if (r.price.Length == 0) return 0; ref float P = ref MemoryMarshal.GetArrayDataReference(r.price); ref float S = ref MemoryMarshal.GetArrayDataReference(r.sum); var inv = Vector256.Create(1f / 16777216f);
            for (int attempt = 0; ; attempt++)
            {
                uint m = attempt == 0 ? number : QuickPeople.Mix(number, 1000u + (uint)attempt); var a = Mix(m, first); var b = Mix(m, second); var u = Vector256.ConvertToSingle((a >>> 8).AsInt32()) * inv; Vector256.CopyTo(Vector256.ConvertToSingle((b >>> 8).AsInt32()) * inv, die);
                // quality: 10% one lower, 10% one higher; condition: anywhere in the range of his kind; what both do to the worth
                var low = (a & Vector256.Create(255u)).AsInt32(); var lv = Vector256.Create(r.q) + Vector256.LessThan(low, Vector256.Create(26)) - (Vector256.LessThan(low, Vector256.Create(51)) & Vector256.GreaterThanOrEqual(low, Vector256.Create(26))); lv = Vector256.Min(Vector256.Max(lv, Vector256.Create(r.qMin)), Vector256.Create(r.qMax)); Vector256.CopyTo(lv, lvl);
                var health = Vector256.Create(r.hpLo) + Vector256.Create(r.hpHi - r.hpLo) * u; Vector256.CopyTo(health, hp); var c = Vector256.Create(0.2f) * Vector256.Min(health, Vector256.Create(0.5f)) + Vector256.Create(4f) * Vector256.Min(Vector256.Max(health - Vector256.Create(0.5f), Vector256<float>.Zero), Vector256.Create(0.1f)) + Vector256.Create(5f / 3f) * Vector256.Min(Vector256.Max(health - Vector256.Create(0.6f), Vector256<float>.Zero), Vector256.Create(0.3f));
                Vector256.CopyTo(Vector256.Shuffle(worth, lv), q); Vector256.CopyTo(Vector256.Shuffle(gain, lv), g); Vector256.CopyTo(c, h);
                int left = r.endless ? 8 : BitOperations.PopCount(Vector256.LessThan(Vector256.Create(QuickPeople.F(QuickPeople.Mix(m, 77u))), stay).ExtractMostSignificantBits()), n = 0, covers = 0; float money = budget, paid = 0f, warm = 0f, cool = 0f; for (int w = 0; w < W; w++) open[w] = may[w]; if (naked) left = 0; ulong openNeed = ~0UL;
                for (int z = 0; z < r.rule.Length; z++)
                {
                    var ru = r.rule[z]; if (ru.skip > 0f && QuickPeople.F(QuickPeople.Mix(m, 300u + (uint)z)) < ru.skip) continue; float all = 0f; for (int o = ru.from; o < ru.to; o++) if ((openNeed >> o & 1) != 0) all += Unsafe.Add(ref S, r.need[o].from + r.need[o].n - 1); if (all <= 0f || n >= 8) continue;
                    float roll = QuickPeople.F(QuickPeople.Mix(m, 200u + (uint)z)) * all; int pick = -1; for (int o = ru.from; o < ru.to; o++) if ((openNeed >> o & 1) != 0) { pick = o; float sum = Unsafe.Add(ref S, r.need[o].from + r.need[o].n - 1); if (roll < sum) break; roll -= sum; }
                    var e = r.need[pick]; int at = Math.Min(Upto(ref Unsafe.Add(ref S, e.from), e.n, roll), e.n - 1); float p = Unsafe.Add(ref P, e.from + at); int id = r.pair[e.from + at]; got[n] = new Picked { pair = id, quality = lvl[n], health = Math.Min(1f, hp[n]) }; money -= p; paid += p; warm += cold[id]; cool += heat[id]; n++; covers |= e.covers; openNeed &= ~e.apartNeed; for (int w = 0; w < W; w++) open[w] &= ~e.apart[w];
                }
                if (naked) return n;
                // the way through the shop: divided by 5, 4, 3, 2; each remainder picks one of the kinds of clothing that are left
                uint x = m, order = 0x43210u; for (int k = 5; k >= 1; k--) { uint d = x % (uint)k; x /= (uint)k; int sh = (int)d * 4; path[5 - k] = (int)(order >> sh & 15); order = order & ((1u << sh) - 1) | order >> sh + 4 << sh; }
                bool any = true; while (any && left > 0 && money > 0f && n < 8)
                {
                    any = false; for (int s = 0; s < 5 && left > 0 && n < 8; s++)
                    {
                        float full = money / Math.Max(h[n], 0.01f), limit = Math.Min(budget, Math.Max(full / q[n], full - g[n])), all = 0f; int c2 = 0; for (int w = 0; w < W && c2 < 64; w++) for (ulong bits = r.tiers[path[s] * W + w] & open[w]; bits != 0 && c2 < 64; bits &= bits - 1) { int j = w * 64 + BitOperations.TrailingZeroCount(bits); var e = r.e[j]; int k = Upto(ref Unsafe.Add(ref P, e.from), e.n, limit); if (k == 0) continue; all += Unsafe.Add(ref S, e.from + k - 1); which[c2] = j; total[c2++] = all; }
                        if (c2 == 0) continue; float roll = die[n] * all; int i = 0; while (i < c2 - 1 && total[i] <= roll) i++;
                        { var e = r.e[which[i]]; if (i > 0) roll -= total[i - 1]; int at = Math.Min(Upto(ref Unsafe.Add(ref S, e.from), e.n, roll), Upto(ref Unsafe.Add(ref P, e.from), e.n, limit) - 1); float p = Unsafe.Add(ref P, e.from + at); int id = r.pair[e.from + at]; money -= Math.Min(p * q[n], p + g[n]) * h[n]; paid += p; got[n] = new Picked { pair = id, quality = lvl[n], health = Math.Min(1f, hp[n]) }; warm += cold[id]; cool += heat[id]; n++; left--; any = true; covers |= e.covers; for (int w = 0; w < W; w++) open[w] &= ~e.apart[w]; }
                    }
                }
                // is it good enough? the game's rules, in its order
                if (attempt >= 80 || budget < 0.001f) return n; if (attempt < 10 && !r.endless && QuickPeople.F(QuickPeople.Mix(m, 90u)) < 0.85f && paid < budget * (0.45f + 0.35f * QuickPeople.F(QuickPeople.Mix(m, 91u)))) continue; if (attempt < 20 && r.torso && (covers & 1) == 0 && QuickPeople.F(QuickPeople.Mix(m, 88u)) < 0.97f) continue; if (attempt < 30 && (covers & 12) == 8 && QuickPeople.F(QuickPeople.Mix(m, 89u)) < 0.8f) continue;
                if (want != NeededWarmth.Any && attempt < WarmTries && !Warm(want, warm, cool, true, outside, lowest, highest)) continue; if (r.legs && (covers & 2) == 0 || woman && r.torso && (covers & 1) == 0) continue; return n;
            }
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)] static Vector256<uint> Mix(uint seed, Vector256<uint> i) { var k = i * 0xcc9e2d51u; k = (k << 15) | (k >>> 17); k *= 0x1b873593u; var h = Vector256.Create(seed) ^ k; h = (h << 13) | (h >>> 19); h = h * 5u + Vector256.Create(0xe6546b64u); h ^= Vector256.Create(0xa8f5c4dau); h ^= h >>> 16; h *= 0x85ebca6bu; h ^= h >>> 13; h *= 0xc2b2ae35u; return h ^ (h >>> 16); }
        // (as PossibleApparelSet.SatisfiesNeededWarmth: safe at this temperature, and enough insulation)
        static bool Warm(NeededWarmth want, float warm, float cool, bool safe, float outside, float lowest, float highest) { if (want == NeededWarmth.Any) return true; if (safe && !(outside >= lowest - warm - 10f && outside <= highest + cool + 10f)) return false; return want == NeededWarmth.Cool ? cool >= -2f : warm >= 52f; }

        // ---- the game's own set of clothes, one for each core, for the free warm layer
        static readonly Type setType = typeof(PawnApparelGenerator).GetNestedType("PossibleApparelSet", AccessTools.all); [ThreadStatic] static object set;
        static readonly Action<object, Pawn> reset = Call<Action<object, Pawn>>(AccessTools.Method(setType, "Reset", new[] { typeof(Pawn) })); static readonly Action<object, NeededWarmth, float, Pawn> addWarmth = Call<Action<object, NeededWarmth, float, Pawn>>(AccessTools.Method(setType, "AddFreeWarmthAsNeeded"));
        static T Call<T>(MethodInfo m) where T : Delegate { if (m == null) return null; var ps = new[] { typeof(object) }.Concat(m.GetParameters().Select(p => p.ParameterType)).ToArray(); var d = new DynamicMethod(m.Name, null, ps, typeof(QuickClothes), true); var il = d.GetILGenerator(); il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Castclass, setType); for (int i = 1; i < ps.Length; i++) il.Emit(OpCodes.Ldarg, (short)i); il.Emit(OpCodes.Callvirt, m); if (m.ReturnType != typeof(void)) il.Emit(OpCodes.Pop); il.Emit(OpCodes.Ret); return (T)d.CreateDelegate(typeof(T)); }
        delegate NeededWarmth WarmthNow(Pawn p, PawnGenerationRequest q, out float outside); static readonly WarmthNow warmthNow = AccessTools.MethodDelegate<WarmthNow>(AccessTools.Method(typeof(PawnApparelGenerator), "ApparelWarmthNeededNow")); static readonly Func<Pawn, PawnGenerationRequest, bool> space = AccessTools.MethodDelegate<Func<Pawn, PawnGenerationRequest, bool>>(AccessTools.Method(typeof(PawnApparelGenerator), "NeedVacuumResistance")); static readonly Func<Pawn, PawnGenerationRequest, float> poison = AccessTools.MethodDelegate<Func<Pawn, PawnGenerationRequest, float>>(AccessTools.Method(typeof(PawnApparelGenerator), "ApparelToxicEnvironmentToAddress"));
        static readonly Action<Apparel, Pawn> dress = AccessTools.MethodDelegate<Action<Apparel, Pawn>>(AccessTools.Method(typeof(PawnApparelGenerator), "PostProcessApparel"));

        static Wardrobe.Table Garments() { var t = Wardrobe.Now(); if (t == null || ReferenceEquals(of, t)) return t; lock (QuickPeople.gate) { if (ReferenceEquals(of, t)) return t; rows.Clear(); var c = new float[t.n]; var h = new float[t.n]; for (int i = 0; i < t.n; i++) { c[i] = t.of[i].InsulationCold; h[i] = t.of[i].InsulationHeat; } cold = c; heat = h; System.Threading.Thread.MemoryBarrier(); of = t; return t; } }

        // (as PawnApparelGenerator.GenerateStartingApparelFor)
        public static bool Give(Pawn p, ref PawnGenerationRequest q)
        {
            var k = p.kindDef; if (!Vector256.IsHardwareAccelerated || k == null || p.apparel == null || !p.RaceProps.ToolUser || !p.RaceProps.IsFlesh || p.RaceProps.IsAnomalyEntity || k.nakedChance > 0f || q.ForceAddFreeWarmLayerIfNeeded || p.IsMutant || ModCompat.OwnClothes(p) || space(p, q) || poison(p, q) > 0f) return false; var t = Garments(); if (t == null) return false;
            var r = QuickPeople.Table(rows, (k, p.Faction?.def, p.gender, p.DevelopmentalStage, p.def), () => Make(t, p)); if (r.leave) return false;
            // his beliefs come first: somebody who goes naked only gets what he has to wear. The player's own people are left out of that, as in the game
            bool naked = p.Ideo != null && IdeoUtility.IdeoPrefersNudityForGender(p.Ideo, p.gender) && (p.Faction == null || !p.Faction.IsPlayer) || !p.IsColonist && p.story?.traits != null && p.story.traits.HasTrait(TraitDefOf.Nudist);
            p.apparel.DestroyAll(); p.outfits?.forcedHandler?.Reset(); float money = k.apparelMoney.RandomInRange; var want = warmthNow(p, q, out float outside); bool hats = Rand.Value < k.apparelAllowHeadgearChance; int seed = Rand.Int; float lowest = 0f, highest = 0f; if (want != NeededWarmth.Any) { lowest = p.GetStatValue(StatDefOf.ComfyTemperatureMin); highest = p.GetStatValue(StatDefOf.ComfyTemperatureMax); }
            Span<Picked> got = stackalloc Picked[8]; int n = Dress(r, p.gender == Gender.Female, QuickPeople.Number(), money, hats, naked, want, outside, lowest, highest, seed, got); bool freezes = false; if (want != NeededWarmth.Any && !k.apparelIgnoreSeasons) { float warm = 0f, cool = 0f; for (int i = 0; i < n; i++) { warm += cold[got[i].pair]; cool += heat[got[i].pair]; } freezes = !Warm(want, warm, cool, true, outside, lowest, highest); }
            QualityCategory least = QualityCategory.Awful; if (p.royalty != null && p.Faction != null) { var title = p.royalty.GetCurrentTitle(p.Faction); if (title != null) least = title.requiredMinimumApparelQuality; }
            if (!freezes) for (int i = 0; i < n; i++) Put(p, t.of[got[i].pair], got[i].quality, got[i].health, least);
            else
            {
                var s = set ??= Activator.CreateInstance(setType, true); reset(s, p); for (int i = 0; i < n; i++) Wardrobe.put(s, t.of[got[i].pair]); addWarmth(s, want, outside, p); var l = Wardrobe.worn(s);
                for (int j = 0; j < l.Count; j++) { int i = 0; while (i < n && !(ReferenceEquals(t.of[got[i].pair].thing, l[j].thing) && ReferenceEquals(t.of[got[i].pair].stuff, l[j].stuff))) i++; if (i < n) Put(p, l[j], got[i].quality, got[i].health, least); else { var a = (Apparel)ThingMaker.MakeThing(l[j].thing, l[j].stuff); QuickWeapons.finish(a, p); if (ApparelUtility.HasPartsToWear(p, a.def)) p.apparel.Wear(a, false); } } reset(s, null);
            }
            var on = p.apparel.WornApparel; for (int i = 0; i < on.Count; i++) { dress(on[i], p); var code = on[i].TryGetComp<CompBiocodable>(); if (code != null && !code.Biocoded && Rand.Chance(q.BiocodeApparelChance)) code.CodeFor(p); } return true;
        }
        static void Put(Pawn p, ThingStuffPair g, int quality, float health, QualityCategory least)
        {
            var a = (Apparel)ThingMaker.MakeThing(g.thing, g.stuff); a.TryGetComp<CompQuality>()?.SetQuality((QualityCategory)Math.Min(6, Math.Max(quality, (int)least)), ArtGenerationContext.Outsider); if (a.def.useHitPoints && health < 1f) a.HitPoints = Math.Max(1, UnityEngine.Mathf.RoundToInt(health * a.MaxHitPoints)); if (ApparelUtility.HasPartsToWear(p, a.def)) p.apparel.Wear(a, false);
        }
    }
}
