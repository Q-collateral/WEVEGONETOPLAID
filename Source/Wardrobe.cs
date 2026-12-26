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
    // Clothes for somebody who is being made. The game knows every garment in every material (1,445 in the game with all expansions, many more with mods). For each person it tries about 20 outfits. For each outfit it copies what he could wear into a list, picks a garment, and takes
    // everything out that doesn't go with it or costs too much, one after the other, shifting the rest of the list along each time.
    // Here every garment in every material has a number, and lists are bitmaps, one bit for each number:
    //   who can wear it (kind of person, gender, age)      made once for each such group, by the game's own rules
    //   which material his faction and his kind may have   made once for each such pair, by the game's own function
    //   what can't be worn together with this garment      made once for each garment and body
    //   what he can still pay                              compared 8 at a time
    // Taking out what doesn't go with a garment is one AND over the whole bitmap. The numbers are in the order of the game's list and the dice are thrown in the same places, so it is the same outfit. What beliefs add or forbid is left to the game (nakedness is asked for in the same place).
    public static class Wardrobe
    {
        public static bool Off; static bool looked, others; public static string why = ""; public static long people, outfits, garments, compared, wrong, notMine; public static void Zero() => people = outfits = garments = compared = wrong = notMine = 0;
        public static string Report() => people + outfits == 0 && why == "" ? "" : $"clothes from numbered garments: {people:N0} people, {outfits:N0} outfits, {garments:N0} garments picked; left to the game {notMine:N0}; compared {compared:N0}, wrong {wrong:N0}{(why == "" ? "" : ", " + why)}";
        const BindingFlags All = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic; static Type Gen => typeof(PawnApparelGenerator); static readonly Type setType = Gen.GetNestedType("PossibleApparelSet", All);
        static bool On { get { if (Off || !PlaidMod.Settings.speedLooks) return false; if (!looked) { looked = true; foreach (var m in new MethodBase[] { AccessTools.Method(Gen, "CanUsePair"), AccessTools.Method(Gen, "CanUseStuff"), AccessTools.Method(Gen, "ApparelRequirementCanUseStuff"), AccessTools.Method(Gen, "GenerateWorkingPossibleApparelSetFor"), AccessTools.Method(setType, "PairOverlapsAnything"), AccessTools.Method(setType, "Add"), AccessTools.Method(typeof(ApparelProperties), "PawnCanWear", new[] { typeof(Pawn), typeof(bool) }), AccessTools.Method(typeof(ApparelProperties), "PawnCanWear", new[] { typeof(Gender), typeof(DevelopmentalStage), }) , AccessTools.PropertyGetter(typeof(ThingStuffPair), "Commonality"), AccessTools.Method(typeof(FactionDef), "CanUseStuffForApparel") }) if (m != null && Optimizations.OthersPatch(m, ModCompat.For.People)) { others = true; why = "another mod changes " + m.DeclaringType.Name + "." + m.Name; break; } } return !others; } }

        // ---------------------------------------------------------------- the numbered garments
        internal sealed class Table
        {
            public List<ThingStuffPair> from, of; public int n, words; public ThingDef[] thing; public float[] price, weight; public ulong[] hats, chancy; public ThingDef[] things; public int[] at;      // at: which of the things each number is
            public readonly ConcurrentDictionary<(ThingDef, BodyDef), ulong[]> apart = new ConcurrentDictionary<(ThingDef, BodyDef), ulong[]>(); public readonly ConcurrentDictionary<(PawnKindDef, FactionDef), ulong[]> stuff = new ConcurrentDictionary<(PawnKindDef, FactionDef), ulong[]>(); public readonly ConcurrentDictionary<(PawnKindDef, Gender, DevelopmentalStage, ThingDef), ulong[]> fits = new ConcurrentDictionary<(PawnKindDef, Gender, DevelopmentalStage, ThingDef), ulong[]>();
            public ConcurrentDictionary<BodyDef, Dictionary<(ApparelLayerDef, BodyPartGroupDef), ulong[]>> places = new ConcurrentDictionary<BodyDef, Dictionary<(ApparelLayerDef, BodyPartGroupDef), ulong[]>>();
        }
        static volatile Table table; static readonly object making = new object();
        static readonly AccessTools.FieldRef<List<ThingStuffPair>> allPairs = AccessTools.StaticFieldRefAccess<List<ThingStuffPair>>(AccessTools.Field(typeof(PawnApparelGenerator), "allApparelPairs"));
        internal static Table Now()
        {
            var t = table; var l = allPairs(); if (l == null) return null; if (t != null && (ModCompat.Sorted || ReferenceEquals(t.from, l) && t.n == l.Count)) return t; if (ModCompat.Sorted) return null;      // (while another mod has taken something out of the list, the table of all of them still holds)
            lock (making)
            {
                t = table; if (t != null && ReferenceEquals(t.from, l) && t.n == l.Count) return t; int n = l.Count, w = (n + 63) / 64; t = new Table { from = l, of = new List<ThingStuffPair>(l), n = n, words = w, thing = new ThingDef[n], price = new float[w * 64], weight = new float[n], hats = new ulong[w], chancy = new ulong[w], at = new int[n] }; Array.Fill(t.price, float.PositiveInfinity); var known = new Dictionary<ThingDef, int>(); var things = new List<ThingDef>();
                for (int i = 0; i < n; i++) { var p = l[i]; t.thing[i] = p.thing; t.price[i] = p.Price; float c = p.Commonality; t.weight[i] = c < 0f ? 0f : c; if (!known.TryGetValue(p.thing, out int k)) { known[p.thing] = k = things.Count; things.Add(p.thing); } t.at[i] = k; if (headgear(p.thing)) t.hats[i >> 6] |= 1UL << i; if (p.thing.generateAllowChance < 1f) t.chancy[i >> 6] |= 1UL << i; }
                t.things = things.ToArray(); return table = t;
            }
        }
        internal static readonly Func<ThingDef, bool> headgear = AccessTools.MethodDelegate<Func<ThingDef, bool>>(AccessTools.Method(typeof(PawnApparelGenerator), "IsHeadgear")); static readonly Func<Pawn, ThingStuffPair, bool> stuffOk = AccessTools.MethodDelegate<Func<Pawn, ThingStuffPair, bool>>(AccessTools.Method(typeof(PawnApparelGenerator), "CanUseStuff"));
        delegate bool Pair(ThingStuffPair p, Pawn who, float money, bool hats, int seed); static readonly Pair canUse = AccessTools.MethodDelegate<Pair>(AccessTools.Method(typeof(PawnApparelGenerator), "CanUsePair"));

        // everything that takes a place (a layer on a part of the body) that this garment takes too
        static ulong[] Apart(Table t, ThingDef d, BodyDef body)
        {
            if (t.apart.TryGetValue((d, body), out var r)) return r; if (!t.places.TryGetValue(body, out var by))
            {
                by = new Dictionary<(ApparelLayerDef, BodyPartGroupDef), ulong[]>(); for (int k = 0; k < t.things.Length; k++) { var mine = new List<int>(); for (int i = 0; i < t.n; i++) if (t.at[i] == k) mine.Add(i); foreach (var layer in t.things[k].apparel.layers) foreach (var g in t.things[k].apparel.GetInterferingBodyPartGroups(body)) { if (!by.TryGetValue((layer, g), out var b)) by[(layer, g)] = b = new ulong[t.words]; foreach (int i in mine) b[i >> 6] |= 1UL << i; } } t.places[body] = by;
            }
            r = new ulong[t.words]; foreach (var layer in d.apparel.layers) foreach (var g in d.apparel.GetInterferingBodyPartGroups(body)) if (by.TryGetValue((layer, g), out var b)) for (int w = 0; w < r.Length; w++) r[w] |= b[w]; return t.apart[(d, body)] = r;
        }
        // the materials his kind and his faction allow, for every number: asked of the game once for each kind and faction
        internal static ulong[] Stuff(Table t, Pawn p)
        {
            var key = (p.kindDef, p.Faction?.def); if (t.stuff.TryGetValue(key, out var r)) return r; r = new ulong[t.words]; for (int i = 0; i < t.n; i++) if (stuffOk(p, t.of[i])) r[i >> 6] |= 1UL << i; return t.stuff[key] = r;
        }
        // (as CanUsePair, without the money, the hat and the chance)
        internal static ulong[] Fits(Table t, Pawn p)
        {
            var key = (p.kindDef, p.gender, p.DevelopmentalStage, p.def); if (t.fits.TryGetValue(key, out var r)) return r; r = new ulong[t.words]; var want = p.kindDef.apparelTags; var not = p.kindDef.apparelDisallowTags; var ok = new bool[t.things.Length];
            for (int k = 0; k < ok.Length; k++) { var a = t.things[k].apparel; bool y = a.PawnCanWear(p, false); if (y && !want.NullOrEmpty()) { y = false; foreach (var q in want) if (a.tags.Contains(q)) { y = true; break; } } if (y && !not.NullOrEmpty()) foreach (var q in not) if (a.tags.Contains(q)) { y = false; break; } ok[k] = y; }
            for (int i = 0; i < t.n; i++) if (ok[t.at[i]]) r[i >> 6] |= 1UL << i; return t.fits[key] = r;
        }
        // which of these 64 cost no more than that: 8 at a time
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static ulong Payable(float[] price, int word, float money)
        {
            ulong r = 0; ref float p = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(price), word * 64); if (Vector256.IsHardwareAccelerated) { var m = Vector256.Create(money); for (int k = 0; k < 8; k++) r |= (ulong)Vector256.LessThanOrEqual(Vector256.LoadUnsafe(ref p, (nuint)(k * 8)), m).ExtractMostSignificantBits() << (k * 8); return r; }
            for (int k = 0; k < 64; k++) if (Unsafe.Add(ref p, k) <= money) r |= 1UL << k; return r;
        }

        // what one person could wear, kept while his outfits are tried
        [ThreadStatic] static ulong[] could, open; [ThreadStatic] static List<ThingStuffPair> couldOf; [ThreadStatic] static int couldVersion; [ThreadStatic] static Table couldIn;
        static readonly AccessTools.FieldRef<List<ThingStuffPair>, int> version = AccessTools.FieldRefAccess<List<ThingStuffPair>, int>("_version");

        // in the place of going through all garments and asking for each whether he could wear it
        static bool Candidates(Pawn p, float money, bool hats, int seed, List<ThingStuffPair> into)
        {
            if (!On) return false; try
            {
                var t = Now(); if (t == null || p.kindDef == null || ModCompat.OwnClothes(p)) { notMine++; return false; } var fits = Fits(t, p); if (could == null || could.Length != t.words) { could = new ulong[t.words]; open = new ulong[t.words]; } into.Clear(); bool chance = !p.kindDef.ignoreApparelAllowChance; people++;
                for (int w = 0; w < t.words; w++)
                {
                    ulong b = fits[w]; if (b != 0) { b &= Payable(t.price, w, money); if (!hats) b &= ~t.hats[w]; if (chance) for (ulong c = b & t.chancy[w]; c != 0; c &= c - 1) { int i = w * 64 + BitOperations.TrailingZeroCount(c); var d = t.thing[i]; if (!Rand.ChanceSeeded(d.generateAllowChance, seed ^ d.shortHash ^ 64128343)) b &= ~(1UL << i); } } could[w] = b; for (ulong c = b; c != 0; c &= c - 1) into.Add(t.of[w * 64 + BitOperations.TrailingZeroCount(c)]);
                }
                couldOf = into; couldVersion = version(into); couldIn = t; if (Every || (people & 255) == 0) Compare(t, p, money, hats, seed, into); return !Off;
            }
            catch (Exception e) { Broke(e); return false; }
        }
        public static bool Every; static void Compare(Table t, Pawn p, float money, bool hats, int seed, List<ThingStuffPair> into) { compared++; int k = 0; bool same = true; for (int i = 0; i < t.n && same; i++) if (canUse(t.of[i], p, money, hats, seed)) { if (k >= into.Count || !ReferenceEquals(into[k].thing, t.of[i].thing) || !ReferenceEquals(into[k].stuff, t.of[i].stuff)) same = false; k++; } if (k != into.Count) same = false; if (!same) { wrong++; Off = true; why = "what " + p.kindDef.defName + " can wear came out differently"; Log.Warning("[Gone to Plaid] Clothes: " + why + "; the game picks them itself from now on."); } }
        static void Broke(Exception e) { Off = true; why = e.GetType().Name + ": " + e.Message; Log.Warning("[Gone to Plaid] Clothes: " + e); }

        // in the place of the rest of one outfit: from "what doesn't go with what he has to wear" to the end
        static bool Outfit(Pawn p, float moneyAtFirst, float money, List<ThingStuffPair> list, object set)
        {
            if (!On) return false; Table t; try
            {
                t = Now(); if (t == null || p.kindDef == null || !ReferenceEquals(list, couldOf) || couldIn != t || version(list) != couldVersion) { notMine++; return false; }
                var body = p.RaceProps.body; var ok = Stuff(t, p); var u = open; for (int w = 0; w < u.Length; w++) u[w] = could[w] & ok[w]; foreach (var a in worn(set)) { var not = Apart(t, a.thing, body); for (int w = 0; w < u.Length; w++) u[w] &= ~not[w]; } outfits++;
                while (true)
                {
                    if (p.Ideo != null && IdeoUtility.IdeoPrefersNudityForGender(p.Ideo, p.gender) && (p.Faction == null || !p.Faction.IsPlayer)) return true; if (!p.IsColonist && p.story?.traits != null && p.story.traits.HasTrait(TraitDefOf.Nudist)) return true;
                    if (Rand.Value < 0.1f && moneyAtFirst < 9999999f) return true; int pick = Pick(u, t.weight); if (pick < 0) return true; var g = t.of[pick]; put(set, g); garments++; money -= g.Price; var gone = Apart(t, g.thing, body); for (int w = 0; w < u.Length; w++) if (u[w] != 0) { ulong b = u[w] & ~gone[w]; u[w] = b == 0 ? 0 : b & Payable(t.price, w, money); }
                }
            }
            catch (Exception e) { Broke(e); throw; }
        }
        // (as TryRandomElementByWeight does it for something it can only go through once: a die for each one after the first that has a chance at all)
        static int Pick(ulong[] u, float[] weight)
        {
            int r = -1; float sum = 0f; for (int w = 0; w < u.Length; w++) for (ulong c = u[w]; c != 0; c &= c - 1) { int i = w * 64 + BitOperations.TrailingZeroCount(c); float x = weight[i]; if (sum == 0f) { r = i; sum = x; continue; } if (Rand.Range(0f, sum + x) >= sum) r = i; sum += x; } return sum == 0f ? -1 : r;
        }
        internal static readonly Action<object, ThingStuffPair> put = Put(); static Action<object, ThingStuffPair> Put() { var d = new DynamicMethod("put", null, new[] { typeof(object), typeof(ThingStuffPair) }, typeof(Wardrobe), true); var il = d.GetILGenerator(); il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Castclass, setType); il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Callvirt, AccessTools.Method(setType, "Add")); il.Emit(OpCodes.Ret); return (Action<object, ThingStuffPair>)d.CreateDelegate(typeof(Action<object, ThingStuffPair>)); }
        internal static readonly Func<object, List<ThingStuffPair>> worn = Worn(); static Func<object, List<ThingStuffPair>> Worn() { var d = new DynamicMethod("worn", typeof(List<ThingStuffPair>), new[] { typeof(object) }, typeof(Wardrobe), true); var il = d.GetILGenerator(); il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Castclass, setType); il.Emit(OpCodes.Ldfld, AccessTools.Field(setType, "aps")); il.Emit(OpCodes.Ret); return (Func<object, List<ThingStuffPair>>)d.CreateDelegate(typeof(Func<object, List<ThingStuffPair>>)); }

        [HarmonyPatch(typeof(PawnApparelGenerator), "GenerateWorkingPossibleApparelSetFor")]
        static class Patch_Outfit
        {
            static bool Prepare() => PlaidMod.Settings.speedLooks;
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code, ILGenerator il)
            {
                var l = code.ToList(); var usable = AccessTools.Field(typeof(PawnApparelGenerator), "usableApparel"); int at = l.FindIndex(c => c.LoadsField(usable)), req = l.FindIndex(c => c.operand is MethodInfo m && m.Name == "GenerateSpecificRequiredApparel");
                if (at < 0 || req < 0 || req > at || !(l[at + 1].operand is MethodInfo q && q.Name == "Clear") || !l[req + 1].IsStloc()) { why = "outfits are put together in another way in this version of the game"; Log.Warning("[Gone to Plaid] Clothes: " + why); return l; }
                var st = l[req + 1]; var money = st.opcode == OpCodes.Stloc_0 ? new CodeInstruction(OpCodes.Ldloc_0) : st.opcode == OpCodes.Stloc_1 ? new CodeInstruction(OpCodes.Ldloc_1) : st.opcode == OpCodes.Stloc_2 ? new CodeInstruction(OpCodes.Ldloc_2) : st.opcode == OpCodes.Stloc_3 ? new CodeInstruction(OpCodes.Ldloc_3) : new CodeInstruction(OpCodes.Ldloc, st.operand);
                var go = il.DefineLabel(); var first = new CodeInstruction(OpCodes.Ldarg_0); first.labels.AddRange(l[at].labels); l[at].labels.Clear(); l[at].labels.Add(go); l.InsertRange(at, new[] { first, new CodeInstruction(OpCodes.Ldarg_1), money, new CodeInstruction(OpCodes.Ldarg_2), new CodeInstruction(OpCodes.Ldsfld, AccessTools.Field(typeof(PawnApparelGenerator), "workingSet")), new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(Wardrobe), nameof(Outfit))), new CodeInstruction(OpCodes.Brfalse, go), new CodeInstruction(OpCodes.Ret) }); return l;
            }
        }
        [HarmonyPatch(typeof(PawnApparelGenerator), nameof(PawnApparelGenerator.GenerateStartingApparelFor))]
        static class Patch_Candidates
        {
            static bool Prepare() => PlaidMod.Settings.speedLooks;
            // the loop "for each garment: could he wear it? then into the list" is stepped over when it was answered from the bitmaps
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code, ILGenerator il)
            {
                var l = code.ToList(); var into = AccessTools.Field(typeof(PawnApparelGenerator), "tmpApparelCandidates"); int at = l.FindIndex(c => c.LoadsField(into)), ask = l.FindIndex(c => c.operand is MethodInfo m && m.Name == "CanUsePair"); int end = ask < 0 ? -1 : l.FindIndex(ask, c => c.opcode == OpCodes.Blt || c.opcode == OpCodes.Blt_S);
                if (at < 0 || ask < at || end < 0 || !(l[at + 1].operand is MethodInfo q && q.Name == "Clear")) { why = "what somebody can wear is asked for in another way in this version of the game"; Log.Warning("[Gone to Plaid] Clothes: " + why); return l; }
                // the four things that are handed to CanUsePair, as they stand there: pawn, money, hats or not, the seed
                int from = ask; while (from > at && !(l[from].operand is FieldInfo f && f.FieldType == typeof(Pawn))) from--; from--; var args = l.GetRange(from, ask - from).Select(c => new CodeInstruction(c.opcode, c.operand)).ToList(); var after = il.DefineLabel(); l[end + 1].labels.Add(after); args[0].labels.AddRange(l[at].labels); l[at].labels.Clear(); args.Add(new CodeInstruction(OpCodes.Ldsfld, into)); args.Add(new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(Wardrobe), nameof(Candidates)))); args.Add(new CodeInstruction(OpCodes.Brtrue, after)); l.InsertRange(at, args); return l;
            }
        }
    }

    // Hair, beard and tattoo. For each the game goes through all there are (80, 41 and 31; mods add hundreds), asks whether this person could have it, adds up the chances and throws one die. Which ones and with what chance depends only on the group somebody belongs to: his beliefs, faction, kind, gender,
    // stage of life and the genes that have a say in hair. So that is worked out once for each group, by the game's own two functions, and after that it is one die.
    public static class Styles
    {
        public static bool Off, Every; static bool looked, others; public static string why = ""; static int beliefs; public static long asked, made, compared, wrong, notMine; public static void Zero() => asked = made = compared = wrong = notMine = 0;
        public static string Report() => asked == 0 ? "" : $"hair, beards and tattoos: picked {asked:N0} times from {groups.Count:N0} groups of people ({made:N0} made); left to the game {notMine:N0}; compared {compared:N0}, wrong {wrong:N0}{(why == "" ? "" : ", " + why)}";
        static bool On { get { if (Off || !PlaidMod.Settings.speedLooks) return false; if (!looked) { looked = true; foreach (var m in new MethodBase[] { AccessTools.Method(typeof(PawnStyleItemChooser), nameof(PawnStyleItemChooser.WantsToUseStyle)), AccessTools.Method(typeof(PawnStyleItemChooser), nameof(PawnStyleItemChooser.TotalStyleItemLikelihood)), AccessTools.Method(typeof(PawnStyleItemChooser), "FrequencyFromGender"), AccessTools.Method(typeof(PawnStyleItemChooser), "FrequencyFromPawnIdentity"), AccessTools.Method(typeof(PawnStyleItemChooser), "AgeAppropriateHairStyle"), AccessTools.Method(typeof(Pawn_GeneTracker), "StyleItemAllowed") }) if (m != null && Optimizations.OthersPatch(m, ModCompat.For.People)) { others = true; why = "another mod changes " + m.DeclaringType.Name + "." + m.Name; break; } } return !others; } }
        readonly struct Key : IEquatable<Key>
        {
            readonly Type what; readonly Ideo ideo; readonly PawnKindDef kind; readonly ThingDef race; readonly FactionDef home; readonly LifeStageDef stage; readonly int bits, genes, beliefs;
            public Key(Type what, Ideo ideo, PawnKindDef kind, ThingDef race, FactionDef home, LifeStageDef stage, int bits, int genes, int beliefs) { this.what = what; this.ideo = ideo; this.kind = kind; this.race = race; this.home = home; this.stage = stage; this.bits = bits; this.genes = genes; this.beliefs = beliefs; }
            public bool Equals(Key o) => what == o.what && ReferenceEquals(ideo, o.ideo) && ReferenceEquals(kind, o.kind) && ReferenceEquals(race, o.race) && ReferenceEquals(home, o.home) && ReferenceEquals(stage, o.stage) && bits == o.bits && genes == o.genes && beliefs == o.beliefs; public override bool Equals(object o) => o is Key k && Equals(k);
            public override int GetHashCode() => HashCode.Combine(what, RuntimeHelpers.GetHashCode(ideo), RuntimeHelpers.GetHashCode(kind), RuntimeHelpers.GetHashCode(home), RuntimeHelpers.GetHashCode(stage), bits, genes, beliefs);
        }
        sealed class Group { public StyleItemDef[] item; public float[] chance; public float all; public ushort[] genes; }
        static readonly ConcurrentDictionary<Key, Group> groups = new ConcurrentDictionary<Key, Group>(); static HashSet<GeneDef> matter; static ByDef<GeneDef, bool> says; public static void Forget() { groups.Clear(); looked = false; others = false; matter = null; }
        // the genes that have a say: those that force or filter hair and beards, and those that a hairstyle asks for
        static HashSet<GeneDef> Matter() { if (matter != null) return matter; var s = new HashSet<GeneDef>(); foreach (var g in DefDatabase<GeneDef>.AllDefsListForReading) if (g.forcedHair != null || g.hairTagFilter != null || g.beardTagFilter != null || g.womenCanHaveBeards) s.Add(g); void Ask<T>() where T : StyleItemDef { foreach (var d in DefDatabase<T>.AllDefsListForReading) if (d.requiredGene != null) s.Add(d.requiredGene); } Ask<HairDef>(); Ask<BeardDef>(); Ask<TattooDef>(); var b = new ByDef<GeneDef, bool>(); foreach (var g in s) b[g] = true; says = b; return matter = s; }
        // does this gene have a say in hair?
        [MethodImpl(MethodImplOptions.AggressiveInlining)] static bool Says(GeneDef g) => says[g];

        internal static bool Try<T>(Pawn p, T otherwise, TattooType? where, out T result) where T : StyleItemDef
        {
            result = null; if (!On) return false; if (p?.kindDef == null || p.IsMutant || p.IsCreepJoiner || p.gender == Gender.None) { notMine++; return false; }
            try
            {
                asked++; Span<ushort> mine = stackalloc ushort[16]; int h = 17, n = 0; var m = Matter(); if (p.genes != null && m.Count > 0) { var l = p.genes.GenesListForReading; for (int i = 0; i < l.Count; i++) { var d = l[i].def; if (Says(d) && l[i].Active) { h = h * 31 + d.shortHash; if (n < 16) mine[n] = d.shortHash; n++; } } }
                int bits = (int)p.gender | (where.HasValue ? 1 + (int)where.Value << 3 : 0) | (p.style != null && p.style.CanWantBeard ? 64 : 0) | (p.genes != null ? 128 : 0) | (Find.IdeoManager?.classicMode == true ? 256 : 0) | (p.DevelopmentalStage.Adult() ? 512 : 0) | n << 10;
                var key = new Key(typeof(T), p.Ideo, p.kindDef, p.def, p.HomeFaction?.def, p.ageTracker?.CurLifeStage, bits, h, beliefs); if (!groups.TryGetValue(key, out var g) || n > 16 || !mine.Slice(0, n).SequenceEqual(g.genes)) { if (groups.Count > 2000) groups.Clear(); groups[key] = g = Make<T>(p, where, m); made++; }
                else if (Every || (asked & 255) == 0) { compared++; var now = Make<T>(p, where, m); if (now.all != g.all || !now.item.SequenceEqual(g.item) || !now.chance.SequenceEqual(g.chance)) { wrong++; Off = true; why = "a group of " + p.kindDef.defName + " came out differently"; Log.Warning("[Gone to Plaid] Hair: " + why + "; the game picks for itself from now on."); return false; } }
                result = g.item.Length == 1 && g.all > 0f ? (T)g.item[0] : g.all == 0f ? otherwise : (T)Pick(g); return true;
            }
            catch (Exception e) when (!(e is PeopleCores.NotHere)) { Off = true; why = e.GetType().Name + ": " + e.Message; Log.Warning("[Gone to Plaid] Hair: " + e); return false; }
        }
        static Group Make<T>(Pawn p, TattooType? where, HashSet<GeneDef> m) where T : StyleItemDef
        {
            var l = new List<StyleItemDef>(); foreach (var d in DefDatabase<T>.AllDefs) if (PawnStyleItemChooser.WantsToUseStyle(p, d, where)) l.Add(d); var g = new Group { item = l.ToArray(), chance = new float[l.Count], genes = p.genes == null ? new ushort[0] : p.genes.GenesListForReading.Where(x => m.Contains(x.def) && x.Active).Select(x => x.def.shortHash).ToArray() };
            for (int i = 0; i < g.item.Length; i++) { float c = PawnStyleItemChooser.TotalStyleItemLikelihood(g.item[i], p); if (c < 0f) c = 0f; g.chance[i] = c; g.all += c; } return g;
        }
        // (as TryRandomElementByWeight does it for a list: one die, and along the chances until it is used up)
        static StyleItemDef Pick(Group g)
        {
            float left = g.all * Rand.Value; var c = g.chance; for (int i = 0; i < c.Length; i++) { if (c[i] <= 0f) continue; left -= c[i]; if (left <= 0f) return g.item[i]; }
            StyleItemDef r = null; float sum = 0f; for (int i = 0; i < c.Length; i++) { if (sum == 0f) { r = g.item[i]; sum = c[i]; continue; } if (Rand.Range(0f, sum + c[i]) >= sum) r = g.item[i]; sum += c[i]; } return r;
        }

        // who has which hair can be changed for a belief (while it is put together, or by the player)
        [HarmonyPatch]
        static class Patch_Beliefs { static bool Prepare() => PlaidMod.Settings.speedLooks; static IEnumerable<MethodBase> TargetMethods() => AccessTools.GetDeclaredMethods(typeof(IdeoStyleTracker)).Where(m => !m.IsAbstract && !m.ContainsGenericParameters && new[] { "SetFrequency", "SetGender", "CopyTo", "ExposeData", "EnsureAtLeastOneStyleItemAvailable", "InitializeDefMaps", "RecalculateAvailableStyleItems" }.Contains(m.Name)); static void Postfix() => System.Threading.Interlocked.Increment(ref beliefs); }
        [HarmonyPatch]
        static class Patch_Pick
        {
            static bool Prepare() => PlaidMod.Settings.speedLooks; static IEnumerable<MethodBase> TargetMethods() { yield return AccessTools.Method(typeof(PawnStyleItemChooser), nameof(PawnStyleItemChooser.RandomHairFor)); yield return AccessTools.Method(typeof(PawnStyleItemChooser), nameof(PawnStyleItemChooser.RandomBeardFor)); yield return AccessTools.Method(typeof(PawnStyleItemChooser), nameof(PawnStyleItemChooser.RandomTattooFor)); }
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code) { foreach (var c in code) { if (c.operand is MethodInfo m && m.IsGenericMethod && m.Name == "ChooseStyleItem" && m.DeclaringType == typeof(PawnStyleItemChooser)) c.operand = AccessTools.Method(typeof(PeopleCores), nameof(PeopleCores.Style)).MakeGenericMethod(m.GetGenericArguments()); yield return c; } }
        }
    }
}
