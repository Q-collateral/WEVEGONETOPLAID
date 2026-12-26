using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace GoneToPlaid
{
    // ================================================================ genes, skin and hair color
    // The game adds the genes of a species one by one, and after each it compares all of them with each other to see which one switches which off, throwing dice where several could win. What comes out depends only on the species.
    // So each species (and each pair, for those that can have a second one) is played through once with every way the dice can fall, and each way is kept with its chance: which gene is switched off by which, whose hair, skin, body, head and fur count. For a person one die picks the way.
    // Skin and hair color of somebody whose species doesn't settle them come from one table of pairs, with the range of skin colors of his faction.
    static class QuickGenes
    {
        sealed class Outcome { public float upto; public int[] by; public int hair = -1, skinBase = -1, body = -1, head = -1, fur = -1, over, overGene = -1; }      // by: which gene switches each one off; over: 0 no color, 1 as the hair, 2 the gene's color, 3 the gene's color a bit lighter or darker
        sealed class Plan { public GeneDef[] g; public bool[] xeno; public Outcome[] o; public int skin = -1, hair = -1; public int[] extra; public bool leave; }
        sealed class State { public int[] by; public bool[] on; public int hair = -1, skinBase = -1, body = -1, head = -1, fur = -1, over, overGene = -1; }
        static volatile bool ready; static readonly ConcurrentDictionary<(XenotypeDef, XenotypeDef, bool, ThingDef, bool), Plan> plans = new ConcurrentDictionary<(XenotypeDef, XenotypeDef, bool, ThingDef, bool), Plan>(); static readonly ConcurrentDictionary<(FactionDef, bool), (GeneDef skin, GeneDef hair, float upto)[]> colorsOf = new ConcurrentDictionary<(FactionDef, bool), (GeneDef, GeneDef, float)[]>(); static GeneDef[] skins, hairs; static List<GeneDef> order;
        public static bool Ready() { if (ready) return true; lock (QuickPeople.gate) { if (ready) return true; try { order = GeneUtility.GenesInOrder; skins = PawnSkinColors.SkinColorGenesInOrder.ToArray(); hairs = ((List<GeneDef>)AccessTools.PropertyGetter(typeof(PawnHairColors), "HairColorGenes").Invoke(null, null)).ToArray(); if (skins.Length == 0 || hairs.Length == 0) throw new Exception("no colors"); return ready = true; } catch (Exception e) when (QuickPeople.genes.Broke(e)) { return false; } } }

        static bool Beats(GeneDef a, GeneDef b, bool ax, bool bx) => ax == bx ? order.IndexOf(a) <= order.IndexOf(b) : ax && !bx;
        // before: his skin was chosen before this step began (Humanoid Alien Races does that)
        static Plan Make(XenotypeDef x, XenotypeDef second, bool young, ThingDef race, bool before)
        {
            var p = new Plan(); if (second != null && !second.inheritable) { p.leave = true; return p; } var l = x.genes.Select(g => (g, xeno: !x.inheritable)).ToList(); if (second != null) l.InsertRange(0, second.genes.Select(g => (g, xeno: false))); var seen = new HashSet<GeneDef>(); l = l.Where(a => a.xeno || seen.Add(a.g)).ToList();
            if (!l.Any(a => a.g.endogeneCategory == EndogeneCategory.Melanin)) { p.skin = before ? 0 : l.Count; l.Insert(p.skin, (skins[skins.Length / 2], false)); } else if (before) { p.leave = true; return p; } if (!l.Any(a => a.g.endogeneCategory == EndogeneCategory.HairColor)) { p.hair = l.Count; l.Add((hairs[0], false)); }
            p.g = l.Select(a => a.g).ToArray(); p.xeno = l.Select(a => a.xeno).ToArray(); int n = p.g.Length; if (p.g.Any(g => g.passionMod != null || g.minAgeActive > 18f) || !ModCompat.PlainGenes(race, x, p.g, p.xeno, skins, hairs)) { p.leave = true; return p; }
            // the order in which the game goes through them: first the implanted ones, then the inherited ones
            var seq = Enumerable.Range(0, n).OrderBy(i => p.xeno[i] ? 0 : 1).ToArray(); var clash = new bool[n, n]; for (int i = 0; i < n; i++) for (int j = 0; j < n; j++) clash[i, j] = p.g[i].ConflictsWith(p.g[j]); var chosen = p.g.Select(g => g.RandomChosen).ToArray(); var found = new Dictionary<string, (State s, double w)>(); var path = new List<(int at, int of)>(); int guard = 0; const int Most = 200000;
            while (guard++ < Most)
            {
                var s = new State { by = Enumerable.Repeat(-1, n).ToArray(), on = new bool[n] }; int step = 0; double w = 1; int Choose(int of) { if (of <= 1) return 0; if (step == path.Count) path.Add((0, of)); int r = path[step].at; step++; w /= of; return r; }
                int Select(Func<int, bool> f) { var t = new List<int>(); foreach (int i in seq) if (s.on[i] && f(i)) { s.by[i] = -1; t.Add(i); } var im = t.Where(i => p.xeno[i]).ToList(); if (im.Count > 0) t = im; return t.Count == 0 ? -1 : t[Choose(t.Count)]; }
                void Over(int c) { if (c < 0 || !chosen[c]) return; s.by[c] = -1; foreach (int i in seq) if (s.on[i] && i != c && clash[i, c]) s.by[i] = c; }
                void Ensure() { bool h = false; int g = -1; foreach (int i in seq) if (s.on[i] && s.by[i] < 0) { if (p.g[i].skinIsHairColor) h = true; else if (p.g[i].skinColorOverride.HasValue) g = i; } s.over = h ? 1 : g >= 0 ? 2 : 0; s.overGene = h ? -1 : g; }
                for (int a = 0; a < n; a++)
                {
                    s.on[a] = true; foreach (int i in seq) if (s.on[i] && !chosen[i]) s.by[i] = -1; for (int u = 0; u < n; u++) for (int v = u + 1; v < n; v++) { int i = seq[u], j = seq[v]; if (!s.on[i] || !s.on[j] || chosen[i] || chosen[j] || !clash[i, j]) continue; if (Beats(p.g[i], p.g[j], p.xeno[i], p.xeno[j])) s.by[j] = i; else s.by[i] = j; }
                    var d = p.g[a]; if (d.skinIsHairColor) { int c = Select(i => p.g[i].skinIsHairColor); if (c >= 0) { s.over = 1; s.overGene = -1; Over(c); } else { s.over = 0; Ensure(); } } if (d.hairColorOverride.HasValue) { int c = Select(i => p.g[i].hairColorOverride.HasValue); if (c >= 0) { s.hair = c; Over(c); } Ensure(); }
                    if (d.skinColorBase.HasValue) { int c = Select(i => p.g[i].skinColorBase.HasValue); if (c >= 0) { Over(c); s.skinBase = c; } } if (d.skinColorOverride.HasValue) { int c = Select(i => p.g[i].skinColorOverride.HasValue); if (c >= 0) { s.over = 3; s.overGene = c; Over(c); } else { s.over = 0; Ensure(); } }
                    if (d.bodyType.HasValue && !young) { int c = Select(i => p.g[i].bodyType.HasValue); if (c >= 0) { Over(c); s.body = c; } } if (!d.forcedHeadTypes.NullOrEmpty()) { int c = Select(i => !p.g[i].forcedHeadTypes.NullOrEmpty()); if (c >= 0) { Over(c); s.head = c; } } if (d.fur != null) { int c = Select(i => p.g[i].fur != null); if (c >= 0) { s.fur = c; Over(c); } }
                    if (d.RandomChosen) { int c = -1; var t = new List<int>(); foreach (int i in seq) if (s.on[i] && s.by[i] < 0 && clash[i, a]) t.Add(i); var im = t.Where(i => p.xeno[i]).ToList(); if (im.Count > 0) t = im; if (t.Count > 0) c = t[Choose(t.Count)]; Over(c); }
                }
                string key = string.Join(",", s.by) + "|" + s.hair + "|" + s.skinBase + "|" + s.over + "|" + s.overGene + "|" + s.body + "|" + s.head + "|" + s.fur; found[key] = found.TryGetValue(key, out var was) ? (was.s, was.w + w) : (s, w);
                while (path.Count > step) path.RemoveAt(path.Count - 1); while (path.Count > 0 && path[path.Count - 1].at + 1 >= path[path.Count - 1].of) path.RemoveAt(path.Count - 1); if (path.Count == 0) break; path[path.Count - 1] = (path[path.Count - 1].at + 1, path[path.Count - 1].of);
            }
            float sum = 0f; p.o = found.Values.Select(f => new Outcome { upto = sum += (float)f.w, by = f.s.by, hair = f.s.hair, skinBase = f.s.skinBase, body = f.s.body, head = f.s.head, fur = f.s.fur, over = f.s.over, overGene = f.s.overGene }).ToArray(); if (guard >= Most || Math.Abs(sum - 1f) > 0.001f) p.leave = true;
            p.extra = Enumerable.Range(0, n).Where(i => !p.g[i].abilities.NullOrEmpty() || !p.g[i].forcedTraits.NullOrEmpty()).ToArray(); return p;
        }
        static (GeneDef skin, GeneDef hair, float upto)[] Colors(FactionDef f, bool cult) => QuickPeople.Table(colorsOf, (f, cult), () =>
        {
            var cs = new List<(GeneDef skin, GeneDef hair, float upto)>(); float s = 0f; var ws = new float[skins.Length]; if (f == null) for (int i = 0; i < ws.Length; i++) ws[i] = skins[i].selectionWeight; else { float lo = f.melaninRange.min, hi = f.melaninRange.max; for (int i = 0; i < ws.Length; i++) { float a = i == 0 ? float.MinValue : skins[i].minMelanin, b = i == ws.Length - 1 ? float.MaxValue : skins[i + 1].minMelanin; ws[i] = hi <= lo ? (lo >= a && lo < b ? 1f : 0f) : Math.Max(0f, Math.Min(hi, b) - Math.Max(lo, a)); } }
            float all = ws.Sum(); for (int i = 0; i < ws.Length; i++) { if (ws[i] <= 0f) continue; float ha = hairs.Sum(h => Hair(h, skins[i], cult)); foreach (var h in hairs) { float w = ws[i] / all * Hair(h, skins[i], cult) / ha; if (w > 0f) cs.Add((skins[i], h, s += w)); } } return cs.ToArray();
        });
        static float Hair(GeneDef h, GeneDef skin, bool cult) => h.selectionWeight * (PawnSkinColors.IsDarkSkin(skin.skinColorBase.Value) ? h.selectionWeightFactorDarkSkin : 1f) * (cult ? h.selectionWeightCultist : 1f);
        static GeneDef HairFor(GeneDef skin, float r, bool cult) { float all = 0f; foreach (var h in hairs) all += Hair(h, skin, cult); r *= all; foreach (var h in hairs) { r -= Hair(h, skin, cult); if (r < 0f) return h; } return hairs[hairs.Length - 1]; }
        static Color Bright(Color c, float f, float r, FloatRange range) => (f == 0f ? c : c * (1f + (2f * r - 1f) * f)).ClampToValueRange(range);

        // (as PawnGenerator.GenerateGenes)
        public static bool Give(Pawn p, XenotypeDef x, uint number)
        {
            var t = p.genes; Gene his = null; { var had = t.GenesListForReading; if (had.Count == 1 && had[0].def.endogeneCategory == EndogeneCategory.Melanin && endos(t).Count == 1) his = had[0]; else if (had.Count > 0) return false; } XenotypeDef second = null; var dc = x.doubleXenotypeChances; if (!dc.NullOrEmpty()) { float r2 = QuickPeople.F(QuickPeople.Mix(number, 5)), up = 0f; for (int i = 0; i < dc.Count; i++) if (r2 < (up += dc[i].chance)) { second = dc[i].xenotype; break; } }
            bool young = p.DevelopmentalStage.Juvenile(); var l = QuickPeople.Table(plans, (x, second, young, p.def, his != null), () => Make(x, second, young, p.def, his != null)); if (l.leave) return false;
            float r = QuickPeople.F(QuickPeople.Mix(number, 0)); int o = 0; while (o < l.o.Length - 1 && l.o[o].upto <= r) o++; var w = l.o[o]; int n = l.g.Length; GeneDef skin = null, hair = null; bool cult = p.Faction != null && p.Faction == Faction.OfHoraxCult;
            if (his != null) { skin = his.def; if (l.hair >= 0) hair = HairFor(skin, QuickPeople.F(QuickPeople.Mix(number, 1)), cult); } else if (l.skin >= 0) { var colors = Colors(p.Faction?.def, cult); float c = QuickPeople.F(QuickPeople.Mix(number, 1)); int lo = 0, hi = colors.Length - 1; while (lo < hi) { int m = lo + hi >> 1; if (colors[m].upto > c) hi = m; else lo = m + 1; } skin = colors[lo].skin; hair = colors[lo].hair; } else if (l.hair >= 0) hair = HairFor(l.g.First(g => g.endogeneCategory == EndogeneCategory.Melanin), QuickPeople.F(QuickPeople.Mix(number, 1)), cult);
            species(t) = x; t.xenotypeName = null; t.iconDef = null; var made = new Gene[n]; bool drawn = false; for (int i = 0; i < n; i++) { if (i == l.skin && his != null) { made[i] = his; continue; } var d = i == l.skin ? skin : i == l.hair ? hair : l.g[i]; var g = d.geneClass == typeof(Gene) ? new Gene() : (Gene)Activator.CreateInstance(d.geneClass); g.def = d; g.pawn = p; g.loadID = Find.UniqueIDsManager.GetNextGeneID(); g.PostMake(); made[i] = g; (l.xeno[i] ? xenos(t) : endos(t)).Add(g); }
            for (int i = 0; i < n; i++) if (w.by[i] >= 0) made[i].overriddenByGene = made[w.by[i]]; cached(t) = null; var s = p.story; if (w.hair >= 0) { var d = made[w.hair].def; s.HairColor = Bright(d.hairColorOverride.Value, d.randomBrightnessFactor, QuickPeople.F(QuickPeople.Mix(number, 2)), GeneTuning.HairColorValueRange); } if (w.skinBase >= 0) s.SkinColorBase = made[w.skinBase].def.skinColorBase.Value;
            if (w.over == 0) s.skinColorOverride = null; else if (w.over == 1) s.skinColorOverride = s.HairColor; else { var d = made[w.overGene].def; s.skinColorOverride = w.over == 2 ? d.skinColorOverride.Value : Bright(d.skinColorOverride.Value, d.randomBrightnessFactor, QuickPeople.F(QuickPeople.Mix(number, 3)), GeneTuning.SkinColorValueRange); }
            if (w.body >= 0) s.bodyType = made[w.body].def.bodyType.Value.ToBodyType(p); if (w.head >= 0 && !s.TryGetRandomHeadFromSet(made[w.head].def.forcedHeadTypes)) s.TryGetRandomHeadFromSet(ModCompat.Heads(DefDatabase<HeadTypeDef>.AllDefs, p).Where(h => h.randomChosen)); if (w.fur >= 0) s.furDef = made[w.fur].def.fur;
            foreach (int i in l.extra) { var d = l.g[i]; if (!d.abilities.NullOrEmpty() && p.abilities != null) foreach (var a in d.abilities) p.abilities.GainAbility(a); if (!d.forcedTraits.NullOrEmpty()) foreach (var f in d.forcedTraits) s.traits.GainTrait(new Trait(f.def, f.degree) { sourceGene = made[i] }, true); } s.traits.RecalculateSuppression();
            // what the game does after every single gene is done once
            recache(t); p.needs?.AddOrRemoveNeedsAsAppropriate(); p.health.hediffSet.DirtyCache(); p.skills?.DirtyAptitudes(); p.Notify_DisabledWorkTypesChanged(); foreach (var g in made) { if (ReferenceEquals(g, his)) continue; if (g.GetType() != typeof(Gene)) g.PostAdd(); else drawn |= g.def.HasDefinedGraphicProperties; } if (drawn) p.Drawer.renderer.SetAllGraphicsDirty(); if (n > 0) ModCompat.GenesChanged(t, made[n - 1].def);
            if (x.generateWithXenogermReplicatingHediffChance > 0f && QuickPeople.F(QuickPeople.Mix(number, 4)) < x.generateWithXenogermReplicatingHediffChance) { var hd = HediffMaker.MakeHediff(HediffDefOf.XenogermReplicating, p); var dis = hd.TryGetComp<HediffComp_Disappears>(); if (dis != null && x.xenogermReplicatingDurationLeftDaysRange != FloatRange.Zero) dis.ticksToDisappear = (int)(x.xenogermReplicatingDurationLeftDaysRange.RandomInRange * 60000f); p.health.AddHediff(hd); }
            if (p.kindDef.forcedHairColor.HasValue) s.HairColor = p.kindDef.forcedHairColor.Value; else if (PawnHairColors.HasGreyHair(p, p.ageTracker.AgeBiologicalYears)) s.HairColor = ModCompat.OldHair(PawnHairColors.RandomGreyHairColor(), p); return true;
        }
        static readonly AccessTools.FieldRef<Pawn_GeneTracker, List<Gene>> xenos = AccessTools.FieldRefAccess<Pawn_GeneTracker, List<Gene>>("xenogenes"), endos = AccessTools.FieldRefAccess<Pawn_GeneTracker, List<Gene>>("endogenes"), cached = AccessTools.FieldRefAccess<Pawn_GeneTracker, List<Gene>>("cachedGenes"); // (nothing noted means the ordinary one)
        internal static XenotypeDef SpeciesOf(Pawn_GeneTracker t) => species(t) ?? XenotypeDefOf.Baseliner;
        internal static readonly AccessTools.FieldRef<Pawn_GeneTracker, XenotypeDef> species = AccessTools.FieldRefAccess<Pawn_GeneTracker, XenotypeDef>("xenotype");
        static readonly Action<Pawn_GeneTracker> recache = AccessTools.MethodDelegate<Action<Pawn_GeneTracker>>(AccessTools.Method(typeof(Pawn_GeneTracker), "RecacheNeeds"));
    }

    // ================================================================ skills
    // All skills lie side by side and are worked out eight at a time: the dice, what the life story and the traits add (one row for each), the age, the limits of his kind of person. What he doesn't do is one number for all skills. The curves of the game are kept as tables of 1,024 steps.
    static class QuickSkills
    {
        static volatile bool ready; static int n, W; static SkillDef[] def; static ByDef<BackstoryDef, float[]> ofStory; static float[][][] ofTrait; static int[] lowest; sealed class Kind { public float extra; public float[] min, max; public bool any; } static ByDef<PawnKindDef, Kind> ofKind; static readonly ConcurrentDictionary<WorkTags, uint> blocked = new ConcurrentDictionary<WorkTags, uint>(); static uint[] must, cannot; static float[] ageMost, ageTimes, levels, normal; static ByDef<GeneDef, float[]> geneBonus; const int Q = 1024; static Vector256<float> usual0, usual1;
        static float[] Row(IEnumerable<(SkillDef s, float a)> l, bool first) { float[] r = null; foreach (var (s, a) in l) { r ??= new float[W]; if (first && r[s.index] != 0f) continue; r[s.index] += a; } return r; }
        public static bool Ready() { if (ready) return true; if (!Avx2.IsSupported) { QuickPeople.skills.Stop("this processor has no AVX2"); return false; } lock (QuickPeople.gate) { if (ready) return true; try { Build(); if (W > 16) { QuickPeople.skills.Stop("more than 16 skills"); return false; } return ready = true; } catch (Exception e) when (QuickPeople.skills.Broke(e)) { return false; } } }
        static void Build()
        {
            var G = typeof(PawnGenerator); def = DefDatabase<SkillDef>.AllDefsListForReading.ToArray(); n = def.Length; W = (n + 7) / 8 * 8; var traits = DefDatabase<TraitDef>.AllDefsListForReading; ofStory = new ByDef<BackstoryDef, float[]>(); ofTrait = new float[traits.Count][][]; lowest = new int[traits.Count]; ofKind = new ByDef<PawnKindDef, Kind>(); must = new uint[traits.Count]; cannot = new uint[traits.Count];
            for (int i = 0; i < traits.Count; i++) if (traits[i].index != i) throw new Exception("two traits have the same number"); foreach (var t in traits) { for (int i = 0; i < n; i++) { if (t.RequiresPassion(def[i])) must[t.index] |= 1u << i; if (t.ConflictsWithPassion(def[i])) cannot[t.index] |= 1u << i; } int lo = t.degreeDatas.Min(d => d.degree); lowest[t.index] = lo; ofTrait[t.index] = new float[t.degreeDatas.Max(d => d.degree) - lo + 1][]; foreach (var d in t.degreeDatas) ofTrait[t.index][d.degree - lo] = d.skillGains.NullOrEmpty() ? null : Row(d.skillGains.Select(g => (g.skill, (float)g.amount)), true); }
            foreach (var b in DefDatabase<BackstoryDef>.AllDefsListForReading) ofStory[b] = b.skillGains.NullOrEmpty() ? null : Row(b.skillGains.Select(g => (g.skill, (float)g.amount)), false); var most = (SimpleCurve)AccessTools.Field(G, "AgeSkillMaxFactorCurve").GetValue(null); var times = (SimpleCurve)AccessTools.Field(G, "AgeSkillFactor").GetValue(null); ageMost = Enumerable.Range(0, 200).Select(a => Math.Max(1f, most.Evaluate(a))).ToArray(); ageTimes = Enumerable.Range(0, 200).Select(a => times.Evaluate(a)).ToArray();
            // the level somebody starts with: the game's curve of chances, turned around (which level belongs to a die of 0 to 1)
            var pt = ((SimpleCurve)AccessTools.Field(G, "LevelRandomCurve").GetValue(null)).Points.ToArray(); double total = 0; for (int i = 0; i + 1 < pt.Length; i++) total += (pt[i + 1].x - pt[i].x) * (pt[i].y + pt[i + 1].y) / 2.0; levels = new float[Q + 1];
            for (int q = 0; q <= Q; q++) { double w = total * q / Q; int i = 0; for (; i + 2 < pt.Length; i++) { double a = (pt[i + 1].x - pt[i].x) * (pt[i].y + pt[i + 1].y) / 2.0; if (w <= a) break; w -= a; } double x0 = pt[i].x, x1 = pt[i + 1].x, y0 = pt[i].y, y1 = pt[i + 1].y, k = (y1 - y0) / (x1 - x0); double d = Math.Abs(k) < 1e-9 ? w / y0 : (-y0 + Math.Sqrt(Math.Max(0, y0 * y0 + 2 * k * w))) / k; levels[q] = (float)Math.Min(x1, x0 + d); }
            normal = new float[Q + 1]; for (int q = 0; q <= Q; q++) normal[q] = (float)Math.Min(4.0, Math.Max(-4.0, Inverse(Math.Min(1 - 3.2e-5, Math.Max(3.2e-5, q / (double)Q)))));
            geneBonus = new ByDef<GeneDef, float[]>(); foreach (var g in DefDatabase<GeneDef>.AllDefsListForReading) geneBonus[g] = Row(def.Select(s => (s, (float)g.AptitudeFor(s))).Where(x => x.Item2 != 0f), false); var us = new float[W]; for (int i = 0; i < n; i++) us[i] = def[i].usuallyDefinedInBackstories ? BitConverter.Int32BitsToSingle(-1) : 0f; usual0 = Vector256.Create(us, 0); usual1 = Vector256.Create(us, W > 8 ? 8 : 0);
        }
        static double Inverse(double p) { double lo = -5, hi = 5; for (int i = 0; i < 50; i++) { double m = (lo + hi) / 2; if (Phi(m) < p) lo = m; else hi = m; } return (lo + hi) / 2; }
        static double Phi(double x) { if (x < 0) return 1 - Phi(-x); double t = 1 / (1 + 0.2316419 * x); return 1 - Math.Exp(-x * x / 2) / Math.Sqrt(2 * Math.PI) * t * (0.319381530 + t * (-0.356563782 + t * (1.781477937 + t * (-1.821255978 + t * 1.330274429)))); }
        static uint Blocked(WorkTags t) => t == 0 ? 0 : QuickPeople.Table(blocked, t, () => { uint m = 0; var types = DefDatabase<WorkTypeDef>.AllDefsListForReading.Where(w => (w.workTags & t) != 0).ToList(); for (int i = 0; i < n; i++) if (def[i].IsDisabled(t, types)) m |= 1u << i; return m; });
        // what somebody doesn't do: life story, traits, genes and his kind, put together once
        static WorkTags NotDone(Pawn p) { var s = p.story; var o = p.kindDef.disabledWorkTags; if (s.Childhood != null) o |= s.Childhood.workDisables; if (s.Adulthood != null) o |= s.Adulthood.workDisables; var l = s.traits.allTraits; for (int i = 0; i < l.Count; i++) if (!l[i].Suppressed) o |= l[i].def.disabledWorkTags; var g = p.genes.GenesListForReading; for (int i = 0; i < g.Count; i++) { var d = g[i].def; if (d.disabledWorkTags != 0 && g[i].Active) o |= d.disabledWorkTags; } return o; }

        static readonly Vector256<uint> idx = Vector256.Create(0u, 1, 2, 3, 4, 5, 6, 7); static readonly Vector256<float> inv = Vector256.Create(1f / 16777216f);
        [MethodImpl(MethodImplOptions.AggressiveInlining)] static Vector256<uint> Mix8(uint seed, Vector256<uint> i) { var k = i * 0xcc9e2d51u; k = (k << 15) | (k >>> 17); k *= 0x1b873593u; var h = Vector256.Create(seed) ^ k; h = (h << 13) | (h >>> 19); h = h * 5u + Vector256.Create(0xe6546b64u); h ^= Vector256.Create(0xa8f5c4dau); h ^= h >>> 16; h *= 0x85ebca6bu; h ^= h >>> 13; h *= 0xc2b2ae35u; return h ^ (h >>> 16); }
        [MethodImpl(MethodImplOptions.AggressiveInlining)] static Vector256<float> Die(uint seed, uint from) => Vector256.ConvertToSingle((Mix8(seed, idx + Vector256.Create(from)) >>> 8).AsInt32()) * inv;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] static unsafe Vector256<float> Table(float[] t, Vector256<float> u) { var x = u * Vector256.Create((float)Q); var i = Vector256.ConvertToInt32(Vector256.Floor(x)); var f = x - Vector256.Floor(x); fixed (float* q = t) { var a = Avx2.GatherVector256(q, i, 4); var b = Avx2.GatherVector256(q + 1, i, 4); return a + (b - a) * f; } }
        static Kind KindOf(PawnKindDef k) { var kd = ofKind[k]; if (kd != null) return kd; kd = new Kind { extra = k.extraSkillLevels, min = Enumerable.Repeat(float.NegativeInfinity, W).ToArray(), max = Enumerable.Repeat(float.PositiveInfinity, W).ToArray() }; if (k.skills != null) foreach (var r in k.skills) if (float.IsInfinity(kd.min[r.Skill.index])) { kd.min[r.Skill.index] = r.Range.min; kd.max[r.Skill.index] = r.Range.max; kd.any = true; } System.Threading.Volatile.Write(ref ofKind[k], kd); return kd; }

        // (as PawnGenerator.GenerateSkills for everybody from 13 on; children are left to the game)
        public static bool Give(Pawn p, uint number)
        {
            int age = p.ageTracker.AgeBiologicalYears; if (age < 13) return false; var list = p.skills.skills; if (list.Count != n) return false; for (int i = 0; i < n; i++) if (!ReferenceEquals(list[i].def, def[i])) return false; var s = p.story; var c = s.Childhood == null ? null : ofStory[s.Childhood]; var a = s.Adulthood == null ? null : ofStory[s.Adulthood]; var kd = KindOf(p.kindDef);
            float most = ageMost[Math.Min(age, 199)] - 1f, times = ageTimes[Math.Min(age, 199)]; Span<int> lv = stackalloc int[16], bonus = stackalloc int[16]; var traits = s.traits.allTraits; uint need = 0, never = 0; for (int i = 0; i < traits.Count; i++) { need |= must[traits[i].def.index]; never |= cannot[traits[i].def.index]; }
            for (int b = 0; b < n; b += 8)
            {
                uint z = 1000u + (uint)b * 16; var one = Vector256<float>.One; var u = Die(number, z); var x = Vector256.ConditionalSelect(b == 0 ? usual0 : usual1, Vector256.Floor(u * Vector256.Create(5f)), Table(levels, u));
                if (c != null) x += Vector256.Create(c, b) * (one + Vector256.Create(0.4f) * Die(number, z + 8)); if (a != null) x += Vector256.Create(a, b) * (one + Vector256.Create(0.4f) * Die(number, z + 16)); for (int i = 0; i < traits.Count; i++) { var tr = traits[i]; if (tr.Suppressed) continue; int ti = tr.def.index; var g = ofTrait[ti][tr.Degree - lowest[ti]]; if (g != null) x += Vector256.Create(g, b); }
                x *= (one + Vector256.Create(most) * Die(number, z + 24)) * Vector256.Create(times); x = Vector256.Max(x, Vector256<float>.Zero);
                x = Vector256.Min(x, Vector256.Create(10f)) + Vector256.Create(0.6f) * Vector256.Min(Vector256.Max(x - Vector256.Create(10f), Vector256<float>.Zero), Vector256.Create(10f)) + Vector256.Create(4f / 7f) * Vector256.Min(Vector256.Max(x - Vector256.Create(20f), Vector256<float>.Zero), Vector256.Create(7f)); x += Vector256.GreaterThan(x, Vector256<float>.Zero) & Vector256.Create(kd.extra);
                if (kd.any) { var lo = Vector256.Create(kd.min, b); var hi = Vector256.Create(kd.max, b); var inside = lo + Vector256.Floor(Die(number, z + 32) * (hi - lo + one)); x = Vector256.ConditionalSelect(Vector256.LessThan(x, lo) | Vector256.GreaterThan(x, hi), inside, x); }
                Vector256.Min(Vector256.Max(Avx.ConvertToVector256Int32(x), Vector256<int>.Zero), Vector256.Create(20)).CopyTo(lv.Slice(b));
            }
            uint off = Blocked(NotDone(p)); var genes = p.genes.GenesListForReading; for (int i = 0; i < genes.Count; i++) { var g = geneBonus[genes[i].def]; if (g != null && genes[i].Active) for (int j = 0; j < n; j++) bonus[j] += (int)g[j]; }
            // passions: how many big and small ones; first those a trait asks for, then from the best skill down
            float num = 5f + normal[(int)(QuickPeople.F(QuickPeople.Mix(number, 2000)) * Q)]; uint coins = QuickPeople.Mix(number, 2001); int big = 0, small = 0; while (num >= 1f) { if (num >= 1.5f) { bool yes = (coins & 1) != 0; coins >>= 1; if (yes) { big++; num -= 1.5f; continue; } } small++; num -= 1f; }
            for (int i = 0; i < n; i++) list[i].levelInt = lv[i]; uint left = ~(off | never) & ((1u << n) - 1); need &= ~off; for (uint m = need; m != 0; m &= m - 1) { int i = BitOperations.TrailingZeroCount(m); if (big > 0) { list[i].passion = Passion.Major; big--; } else { list[i].passion = Passion.Minor; small--; } }
            while ((big > 0 || small > 0) && left != 0) { int best = -1, at = 0; for (uint m = left; m != 0; m &= m - 1) { int i = BitOperations.TrailingZeroCount(m); int v = Math.Min(20, Math.Max(0, lv[i] + bonus[i])); if (v > best) { best = v; at = i; } } left &= ~(1u << at); if (big > 0) { list[at].passion = Passion.Major; big--; } else { list[at].passion = Passion.Minor; small--; } }
            return true;
        }
    }
}
