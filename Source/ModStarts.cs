// Slow steps of the start that other mods bring with them, or that only become slow with very many things in the game. Found in a recording of a start with 342 mods (26 December 2026).
// Every one gives the same result as the original. Where the other mod's code looks different than expected, it is left alone.
//  1. Adaptive Storage Framework puts the finished entries (after inheritance) back into the big document: for each one it searches the document from the front for the entry before it.
//     Here the old ones are taken out together at the end, in one pass.
//  2. Custom Weapons Expanded looks at every entry that is read with two XPath searches; a look at the direct children says for nearly all of them that there is nothing to do.
//     It also looks up the same type names again for each weapon, through all assemblies. They are remembered until another assembly is loaded.
//  3. Alpha Implants asks every thing for its recipes, and each time the game goes through all recipes. Here the recipes are gone through once, right before, and handed out.
//  5. Patch files that ask, inside a condition, for a path from the top of the document again (Armor Platform Framework: all factions, eight times for every trader): that inner path has one answer
//     for all, so it is looked up once.
//  6. Combat Extended measures the outlines of all animals and plants before the main menu shows. The same work is done in small steps while the main menu is up, and what is left before a game starts.
//  7. The Dead Man's Switch - Synthriada compares all genes by their features. The same sums in the same order, on numbered rows instead of dictionaries.
//  8. Exosuit Framework made its list of old and new names anew for every piece of every definition. Now once.
//  9. Character Editor put together its list of turrets anew for every thing in the game, after the main menu. Now once.
// 10. The index that the game's own .NET keeps of all entries: after many new ones it is numbered anew once instead of looking for the place of each (EntryIndex).
// 11. Every step of a think tree looks up by name whether its kind has a priority of its own. Once for each kind.
// 12 to 15: StartSteps.cs.
//  4. The game asks of every recipe whether it is a surgery, while it works out what a research project unlocks, and each time it goes through all things. Also once for all.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Xml;
using HarmonyLib;
using RimWorld;
using Verse;

namespace GoneToPlaid
{
    public static class ModStarts
    {
        const string Id = "wevegone.toplaid.modstarts";
        static readonly List<string> on = new List<string>(), off = new List<string>(); static readonly Dictionary<string, double> ms = new Dictionary<string, double>(); static bool took;

        // from the mod's constructor, before the data files are read
        public static void Begin()
        {
            var h = new Harmony(Id); AppDomain.CurrentDomain.AssemblyLoad += (o, e) => { lock (types) { types.Clear(); } };
            void Part(string name, Func<bool> put) { try { if (put()) on.Add(name); } catch (Exception e) { off.Add(name + ": " + (e.InnerException ?? e).Message); } }
            Part("data files opened ahead", () => DataFilesAhead.Put()); Part("numbers of called functions", () => CallNumbers.Put(h2)); Part("code changes in groups", () => { ChangeGroups.Error = s => Log.Error("[Gone to Plaid] A change of code couldn't be compiled and was taken back: " + s); ChangeGroups.Put(h, System.IO.Path.Combine(GenFilePaths.SaveDataFolderPath, "WeveGoneToPlaid")); ChangeGroups.Loops(h, Named.Type); return true; }); Part("Harmony's repeated questions", () => AskedOnce.Put(h)); Part("types by name", () => TypeTable.Put(h)); Part("picture sheets kept on the disk", () => SheetsKept.Put(h)); Part("think trees, numbers", () => ThinkNumbers.Put(h));
            Part("Adaptive Storage Framework, finished entries", () => Entries(h)); Part("Custom Weapons Expanded, projectiles", () => Weapons(h)); Part("surgeries", () => Surgeries(h)); Part("think trees", () => Thinking(h));
            Part("conditions in patch files", () => Paths.Put(h)); Part("the index of the data entries", () => EntryIndex.Put(h)); Part("Combat Extended, outlines", () => Outlines.Put(h)); Part("Synthriada, genes", () => GeneRows.Put(h)); Part("Exosuit Framework, old names", () => OldNames.Put(h)); Part("Character Editor, turrets", () => EditorLists.Put(h2));
        }
        static readonly Harmony h2 = new Harmony(Id + ".menu");      // stays in: Character Editor makes its lists after the main menu is up
        // at the main menu: everything here is only for the start
        public static void End()
        {
            if (took) return; took = true;
            ChangesTogether.Begin(); try { new Harmony(Id).UnpatchAll(Id); } catch (Exception e) { off.Add("taking out: " + e.Message); } finally { var e = ChangesTogether.End(); if (e != null) off.Add("taking out: " + e.Message); ChangesTogether.Out(); Say("code changes in groups", ChangesTogether.Report()); } Say("Harmony's repeated questions", AskedOnce.Report()); AskedOnce.Forget(); Say("picture sheets kept on the disk", SheetsKept.Report()); SheetsKept.Forget();
            lock (types) types.Clear(); own.Clear(); GeneRows.Forget(); OldNames.Forget(); EntryIndex.Forget(); Say("types by name", $"{TypeTable.missed} of {TypeTable.asked} questions through {TypeTable.types:N0} types"); TypeTable.Forget(); Say("think trees, numbers", $"{ThinkNumbers.given:N0} given"); ThinkNumbers.Forget(); Say("numbers of called functions", $"{CallNumbers.made:N0} looked for, {CallNumbers.kept:N0} remembered" + (CallNumbers.wrong == "" ? "" : "; switched off: " + CallNumbers.wrong)); Say("data files opened ahead", DataFilesAhead.Report()); if (EntryIndex.times > 0) for (int i = 0; i < on.Count; i++) if (on[i] == "the index of the data entries") on[i] += $" (numbered anew {EntryIndex.times} times for {EntryIndex.entries:N0} entries)";
        }
        static void Say(string name, string what) { int i = on.IndexOf(name); if (i >= 0 && what != "") on[i] += " (" + what + ")"; }
        public static string Report() => on.Count == 0 && off.Count == 0 ? "" : "Other mods' slow steps, shortened: " + string.Join(", ", on.Select(n => n + (ms.TryGetValue(n, out var t) ? $" ({t:0} ms)" : ""))) + (off.Count > 0 ? "; left as they are: " + string.Join("; ", off) : "");
        internal static void Took(string name, long since) { ms[name] = ms.GetValueOrDefault(name) + (Stopwatch.GetTimestamp() - since) * 1000.0 / Stopwatch.Frequency; }

        // private fields of the game that hold the answers
        static readonly AccessTools.FieldRef<ThingDef, List<RecipeDef>> recipesOf = AccessTools.FieldRefAccess<ThingDef, List<RecipeDef>>("allRecipesCached");
        static readonly AccessTools.FieldRef<RecipeDef, bool?> surgery = AccessTools.FieldRefAccess<RecipeDef, bool?>("isSurgeryCached");
        static readonly AccessTools.FieldRef<ResearchProjectDef, List<Def>> unlocked = AccessTools.FieldRefAccess<ResearchProjectDef, List<Def>>("cachedUnlockedDefs");

        // ---- 1. finished entries put back into the document
        static bool Entries(Harmony h)
        {
            var t = Named.Type("PostInheritanceOperation.PatchQueue"); if (t == null) return false; var m = AccessTools.DeclaredMethod(t, "ApplyXmlInheritanceOnDocument", new[] { typeof(XmlDocument) }); if (m == null) throw new Exception("its function has another name");
            h.Patch(m, prefix: H(nameof(OldPre)), transpiler: H(nameof(OldSwap)), finalizer: H(nameof(OldFin))); if (swapped != 1) { h.Unpatch(m, HarmonyPatchType.All, Id); throw new Exception("its code looks different than expected (" + swapped + ")"); }
            return true;
        }
        internal static HarmonyMethod H(string n) => new HarmonyMethod(typeof(ModStarts), n);
        static int swapped; static XmlNode from; static HashSet<XmlNode> old; static long oldAt;
        static void OldPre(XmlDocument __0) { oldAt = Stopwatch.GetTimestamp(); from = __0?.DocumentElement; old = new HashSet<XmlNode>(ReferenceEqualityComparer.Instance); }
        static IEnumerable<CodeInstruction> OldSwap(IEnumerable<CodeInstruction> code)
        {
            var remove = AccessTools.Method(typeof(XmlNode), nameof(XmlNode.RemoveChild)); var l = code.ToList(); swapped = l.Count(c => c.Calls(remove)); if (swapped != 1) return l;
            foreach (var c in l) if (c.Calls(remove)) { c.opcode = OpCodes.Call; c.operand = AccessTools.Method(typeof(ModStarts), nameof(Later)); } return l;
        }
        public static XmlNode Later(XmlNode parent, XmlNode child)
        {
            if (old == null || !ReferenceEquals(parent, from) || !ReferenceEquals(child?.ParentNode, parent)) return parent.RemoveChild(child); old.Add(child); return child;
        }
        // the first child can be taken out without a search, and one can be put at the end without one
        static void OldFin()
        {
            var o = old; var p = from; old = null; from = null; if (o == null || p == null || o.Count == 0) return;
            if (o.Count < 8) foreach (var x in o) p.RemoveChild(x);
            else { EntryIndex.Drop(p.OwnerDocument); var all = new List<XmlNode>(o.Count * 2); for (var c = p.FirstChild; c != null; c = c.NextSibling) all.Add(c); foreach (var c in all) p.RemoveChild(c); foreach (var c in all) if (!o.Contains(c)) p.AppendChild(c); }
            Took("Adaptive Storage Framework, finished entries", oldAt);
        }

        // ---- 2. Custom Weapons Expanded
        static bool Weapons(Harmony h)
        {
            var look = Method("CWE.HarmonyPatches.ProjectileInheritanceXml", "ResolvedNodePostfix"); var read = Method("CWE.ProjectileInheritanceExtension", "LoadDataFromXmlCustom"); if (look == null && read == null) return false;
            var p = look?.GetParameters(); if (look != null && (p.Length != 1 || p[0].ParameterType != typeof(XmlNode).MakeByRefType() || look.ReturnType != typeof(void))) throw new Exception("its look at entries is another one than expected");
            if (look != null) h.Patch(look, prefix: H(nameof(HasProjectile)), transpiler: H(nameof(Names))); if (read != null) h.Patch(read, transpiler: H(nameof(Names))); return true;
        }
        static MethodInfo Method(string type, string name) { var t = Named.Type(type); return t == null ? null : AccessTools.DeclaredMethod(t, name); }
        // the original goes on when there is a child "projectile", or a child of "graphicData" with the attribute FromOriginal
        public static bool HasProjectile(ref XmlNode __0)
        {
            if (__0 == null) return false;
            for (var c = __0.FirstChild; c != null; c = c.NextSibling)
            {
                var s = c.LocalName; if (s == "projectile") return true;
                if (s == "graphicData") for (var g = c.FirstChild; g != null; g = g.NextSibling) if (g is XmlElement e && e.HasAttribute("FromOriginal")) return true;
            }
            return false;
        }
        static IEnumerable<CodeInstruction> Names(IEnumerable<CodeInstruction> code)
        {
            var slow = AccessTools.Method(typeof(AccessTools), nameof(AccessTools.TypeByName), new[] { typeof(string) });
            foreach (var c in code) { if (c.Calls(slow)) { c.opcode = OpCodes.Call; c.operand = AccessTools.Method(typeof(ModStarts), nameof(TypeByName)); } yield return c; }
        }
        static readonly Dictionary<string, Type> types = new Dictionary<string, Type>();
        public static Type TypeByName(string name)
        {
            if (name == null) return AccessTools.TypeByName(name); lock (types) if (types.TryGetValue(name, out var t)) return t;
            int before = AppDomain.CurrentDomain.GetAssemblies().Length; var found = AccessTools.TypeByName(name); if (AppDomain.CurrentDomain.GetAssemblies().Length == before) lock (types) types[name] = found; return found;
        }

        // ---- 3. every thing's recipes, for a mod that is about to ask every thing for them
        public static void BeforeStart(Type t)
        {
            if (t == null || t.Name != "AlphaImplants" || t.FullName != "VFECore.AlphaImplants" || PlaidMod.Settings?.speedModStarts != true) return;
            try
            {
                long at = Stopwatch.GetTimestamp(); const string name = "Alpha Implants, recipes of all things"; var info = Harmony.GetPatchInfo(AccessTools.PropertyGetter(typeof(ThingDef), nameof(ThingDef.AllRecipes)));
                if (info != null && (info.Transpilers.Count > 0 || info.Prefixes.Count > 0)) { off.Add(name + ": another mod changes how recipes are asked for"); return; }
                Recipes(DefDatabase<ThingDef>.AllDefsListForReading, DefDatabase<RecipeDef>.AllDefsListForReading); on.Add(name); Took(name, at);
            }
            catch (Exception e) { off.Add("recipes of all things: " + e.Message); }
        }
        public static void Recipes(List<ThingDef> things, List<RecipeDef> recipes)
        {
            var by = new Dictionary<ThingDef, List<RecipeDef>>(ReferenceEqualityComparer.Instance);
            foreach (var r in recipes) { var u = r.recipeUsers; if (u == null) continue; foreach (var t in u) { if (t == null) continue; if (!by.TryGetValue(t, out var l)) by[t] = l = new List<RecipeDef>(); if (l.Count == 0 || !ReferenceEquals(l[l.Count - 1], r)) l.Add(r); } }
            foreach (var t in things)
            {
                ref var kept = ref recipesOf(t); if (kept != null) continue; var l = new List<RecipeDef>(); if (t.recipes != null) for (int i = 0; i < t.recipes.Count; i++) l.Add(t.recipes[i]); if (by.TryGetValue(t, out var more)) l.AddRange(more); kept = l;
            }
        }

        // ---- 11. every step of a think tree asks when it is made whether its kind has its own priority, by looking through its functions; with many mods the trees have so many steps that this takes seconds
        static readonly System.Collections.Concurrent.ConcurrentDictionary<(Type, string), bool> own = new(); 
        static bool Thinking(Harmony h) { var m = AccessTools.DeclaredMethod(typeof(GenTypes), nameof(GenTypes.IsMethodOverriden), new[] { typeof(Type), typeof(string) }); if (m == null) throw new Exception("not found"); h.Patch(m, prefix: H(nameof(OwnPre)), postfix: H(nameof(OwnPost))); return true; }
        public static bool OwnPre(Type __0, string __1, ref bool __result, out bool __state) { if (__0 != null && __1 != null && own.TryGetValue((__0, __1), out bool b)) { __result = b; __state = true; return false; } __state = false; return true; }
        public static void OwnPost(Type __0, string __1, bool __result, bool __state) { if (!__state && __0 != null && __1 != null) own[(__0, __1)] = __result; }

        // ---- 4. which recipes are surgeries: asked of all of them, one after the other, by the first research project that wants to know what it unlocks
        static bool Surgeries(Harmony h)
        {
            var m = AccessTools.PropertyGetter(typeof(ResearchProjectDef), nameof(ResearchProjectDef.UnlockedDefs)); if (m == null) throw new Exception("not found");
            h.Patch(m, prefix: H(nameof(BeforeUnlocked))); return true;
        }
        static void BeforeUnlocked(ResearchProjectDef __instance)
        {
            if (unlocked(__instance) != null || took) return; long at = Stopwatch.GetTimestamp(); if (Surgeries(DefDatabase<ThingDef>.AllDefsListForReading, DefDatabase<RecipeDef>.AllDefsListForReading) > 0) Took("surgeries", at);
        }
        public static int Surgeries(List<ThingDef> things, List<RecipeDef> recipes)
        {
            int open = 0; foreach (var r in recipes) if (!surgery(r).HasValue) open++; if (open < 32) return 0;
            var cut = new HashSet<RecipeDef>(ReferenceEqualityComparer.Instance); foreach (var t in things) if (t.category == ThingCategory.Pawn && t.recipes != null) foreach (var r in t.recipes) if (r != null) cut.Add(r);
            foreach (var r in recipes)
            {
                if (surgery(r).HasValue) continue; bool yes = cut.Contains(r); bool hole = false; if (!yes && r.recipeUsers != null) foreach (var t in r.recipeUsers) { if (t == null) { hole = true; break; } if (t.category == ThingCategory.Pawn) { yes = true; break; } }
                if (!hole) surgery(r) = yes;      // an empty place in the list is for the game to deal with
            }
            return open;
        }
    }
}
