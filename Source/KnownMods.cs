// Which of the other mods are known to work beside this one, which are still being tested and which nobody has looked at. The answers are in KnownMods.txt in this mod's folder, one mod per
// line; the page COMPATIBILITY.md is made from the same file. Said once when the main menu is up (a mod can't say anything while it is only being ticked in the list: its code isn't loaded before
// the next start), and in the mod menu, when mods are switched on while this one runs. Only mods that weren't told before are a reason to say something again.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using GoneToPlaid.Benchmark;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace GoneToPlaid
{
    public static class KnownMods
    {
        public enum State { Works, Testing, Problem, Unknown }
        public sealed class Other { public string id, name, steam, why = "", version = "", code = ""; public State state; public bool listed, updated; public int shared = -1, own = -1; public List<string[]> needs = new List<string[]>(); public ModMetaData mod; }
        public const string Page = "https://github.com/Q-collateral/WEVEGONETOPLAID/issues/new?template=mod_list.yml", Id = "wevegone.toplaid.known";
        // 0.9.4, or 0.9.4.1 when there is a fourth number
        public static string Number { get { var v = typeof(KnownMods).Assembly.GetName().Version; return v.ToString(v.Revision > 0 ? 4 : 3); } }
        const int Shown = 30;
        // blue: compatible (every mod without code of its own is: it can't change the game's code); yellow: in testing; red: not tested, or not compatible
        const string Blue = "#5AAFFF", Yellow = "#FFD84A", Red = "#FF6060"; public static string ColourOf(State s) => s == State.Works ? Blue : s == State.Testing ? Yellow : Red;
        public static string In(State s, string text) => "<color=" + ColourOf(s) + ">" + text + "</color>";
        static Dictionary<string, (State state, string why, string codes)> known; public static string Problem = "";
        public static string ListPath => Path.Combine(Bench.Folder, "ModList.txt");
        static string FilePath => Path.Combine(PlaidMod.Instance.Content.RootDir, "KnownMods.txt");

        // C = works beside this mod, T = in testing, X = a known problem. Then the mod's id, its name, for X what the problem is, and a short number for each of its
        // code files as it was when it was looked at; tabs in between. A line that begins with G has the version of the game the list was made with
        public static Dictionary<string, (State state, string why, string codes)> Read(IEnumerable<string> lines)
        {
            var d = new Dictionary<string, (State, string, string)>(StringComparer.OrdinalIgnoreCase); foreach (var line in lines)
            {
                var c = line.Split('\t'); if (c.Length < 2 || c[0].Length != 1 || c[1].Trim() == "") continue; State s; switch (c[0][0]) { case 'C': s = State.Works; break; case 'T': s = State.Testing; break; case 'X': s = State.Problem; break; default: continue; }
                d[c[1].Trim()] = (s, c.Length > 3 ? c[3].Trim() : "", c.Length > 4 ? c[4].Trim() : "");
            }
            return d;
        }
        static Dictionary<string, (State state, string why, string codes)> Known { get { if (known != null) return known; try { var l = File.ReadAllLines(FilePath); madeWith = GameOf(l); return known = Read(l); } catch (Exception e) { Problem = e.Message; return known = Read(new string[0]); } } }

        // the same mod can be there twice, from Steam and as a folder of one's own: the game then puts "_steam" behind one of the ids
        static string Plain(string id) => id != null && id.EndsWith("_steam", StringComparison.OrdinalIgnoreCase) ? id.Substring(0, id.Length - 6) : id;
        static bool Mine(string id) => Plain(id).StartsWith("wevegone.toplaid", StringComparison.OrdinalIgnoreCase);
        static string madeWith = ""; public static string GameOf(IEnumerable<string> lines) => lines.Select(l => l.Split('\t')).Where(c => c.Length > 1 && c[0] == "G").Select(c => c[1].Trim()).FirstOrDefault() ?? "";
        public static State StateOf(string id, Dictionary<string, (State state, string why, string codes)> k, out string why) { if (k.TryGetValue(Plain(id), out var v)) { why = v.why; return v.state; } why = ""; return State.Unknown; }

        // the mods that are switched on, in the order they load, without the game's own parts and this mod
        public static List<Other> Active(out bool mine)
        {
            mine = false; var l = new List<Other>(); foreach (var m in ModsConfig.ActiveModsInLoadOrder)
            {
                if (m == null || m.Official) continue; string id = m.PackageIdNonUnique; if (Mine(id)) { mine = true; continue; } string steam = ""; try { steam = SteamNo(steamId?.Invoke(m, null)?.ToString()); } catch { }
                var s = StateOf(id, Known, out var why); var o = new Other { id = Plain(id), name = Clean(m.Name), steam = steam, state = s, why = why, mod = m, listed = Known.ContainsKey(Plain(id)) }; try { o.version = Clean(m.ModVersion ?? ""); if (o.version == "(no name)") o.version = ""; } catch { } try { Look(o); } catch { } try { if (m.Dependencies != null) foreach (var d in m.Dependencies) if (d?.packageId != null) o.needs.Add(new[] { d.packageId }.Concat(d.alternativePackageIds ?? new List<string>()).Select(Plain).ToArray()); } catch { } l.Add(o);
            }
            return l;
        }
        // What can be seen of a mod that is running: whether it is still the one that was looked at, whether it has code, and how many of the functions this mod changes it changes too. That can't
        // prove that two mods work together, so blue is only for what was played with; but it says where problems can come from, and an update isn't taken for what was tested before.
        static Dictionary<System.Reflection.Assembly, int> shared; static Dictionary<string, ModContentPack> running; static HashSet<string> all;
        public static string Short(System.Reflection.Assembly a) { try { return a.ManifestModule.ModuleVersionId.ToString("N").Substring(0, 8); } catch { return ""; } }
        static void Look(Other o)
        {
            if (shared == null) shared = CompatReport.Shared(); running ??= LoadedModManager.RunningModsListForReading.GroupBy(p => Plain(p.PackageIdPlayerFacing), StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase); if (!running.TryGetValue(o.id, out var pack)) { if (o.state == State.Unknown && o.mod != null && !Directory.EnumerateFiles(o.mod.RootDir.FullName, "*.dll", SearchOption.AllDirectories).Any()) o.state = State.Works; return; }
            var code = pack.assemblies.loadedAssemblies; Known.TryGetValue(o.id, out var k); all ??= new HashSet<string>(Known.Values.SelectMany(v => v.codes.Split(' ')).Where(c => c != ""));
            Judge(o, code.Select(Short).ToList(), code.Sum(a => shared.TryGetValue(a, out int n) ? n : 0), k.codes ?? "", all);
        }
        public static void Judge(Other o, List<string> code, int same, string codes, HashSet<string> others)
        {
            o.own = code.Count; o.shared = same; o.code = string.Join(" ", code); var seen = new HashSet<string>(codes.Split(' ').Where(c => c != "")); o.updated = o.listed && code.Any(c => !seen.Contains(c) && !others.Contains(c));      // (many mods bring the same library along: .NET then takes the first one for all of them)
            // no code of its own: compatible, and nothing more to say (a mod on the list that should have code but has none running stays what it was)
            if (code.Count == 0 && codes == "" && o.state != State.Problem) { o.state = State.Works; o.why = ""; }
            else if (o.state == State.Works && o.updated) { o.state = State.Testing; o.why = codes == "" ? "has code of its own since an update" : "updated since it was tested"; } else if (o.state == State.Testing && o.updated) o.why = "updated since it was looked at";
            // not on the list: only what the look at it says
            else if (o.state == State.Unknown) { if (same == 0) { o.state = State.Testing; o.why = "new"; } else o.why = "changes " + same + " of the functions this mod changes"; }
        }
        // (asked for by name: the game's version without Steam has no such thing)
        static readonly System.Reflection.MethodInfo steamId = AccessTools.DeclaredMethod(typeof(ModMetaData), "GetPublishedFileId");
        static string SteamNo(string s) => ulong.TryParse(s, out ulong n) && n != 0 && n != ulong.MaxValue ? s : "";
        static string Clean(string s) => string.IsNullOrWhiteSpace(s) ? "(no name)" : s.StripTags().Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ').Trim();

        // ================================================================ what is said
        static int Count(List<Other> l, State s) => l.Count(x => x.state == s);
        public static List<string> New(List<Other> l, ICollection<string> told) => l.Where(x => x.state != State.Works && !told.Contains(x.id)).Select(x => x.id).ToList();
        public static string Message(List<Other> l, bool everything = false)
        {
            var b = new StringBuilder(); int t = Count(l, State.Testing), u = Count(l, State.Unknown), x = Count(l, State.Problem);
            int w = Count(l, State.Works); string N(int n, State s, string one, string many) => In(s, n + " " + (n == 1 ? one : many)); var parts = new List<string>(); if (x > 0) parts.Add(N(x, State.Problem, "is not compatible", "are not compatible")); if (u > 0) parts.Add(N(u, State.Unknown, "is not tested", "are not tested")); if (t > 0) parts.Add(N(t, State.Testing, "is in testing", "are in testing")); if (w > 0) parts.Add(N(w, State.Works, "is compatible", "are compatible"));
            b.Append("This mod is a beta. Of your ").Append(l.Count).Append(l.Count == 1 ? " other mod: " : " other mods: ").Append(string.Join(", ", parts)).Append(".\n").Append(In(State.Unknown, "Red: not tested or not compatible")).Append("   ").Append(In(State.Testing, "Yellow: in testing, problems are possible")).Append("   ").Append(In(State.Works, "Blue: compatible")); b.Append("\n\nBack up your saves before you play.\n"); if (NewerGame != "") b.Append(NewerGame).Append('\n'); int late = l.Count(o => o.updated); if (late > 0) b.Append(late).Append(late == 1 ? " mod was" : " mods were").Append(" updated since this list was made, so nobody has tried the new version with this mod yet.\n");
            void Part(State s, string title) { var p = l.Where(o => o.state == s).OrderBy(o => o.name, StringComparer.OrdinalIgnoreCase).ToList(); if (p.Count == 0) return; b.Append("\n<b>").Append(In(s, title + " (" + p.Count + ")")).Append("</b>\n"); int most = everything ? int.MaxValue : Shown; foreach (var o in p.Take(most)) { b.Append("  - ").Append(In(s, o.name)); string say = everything ? Say(o) : o.why; if (say != "") b.Append(": ").Append(say); b.Append('\n'); } if (p.Count > most) b.Append("  and ").Append(p.Count - Shown).Append(" more: they are all in the mod list\n"); }
            Part(State.Problem, "Not compatible"); Part(State.Unknown, "Not tested"); Part(State.Testing, "In testing"); Part(State.Works, "Compatible");
            if (everything) return b.ToString(); b.Append("\n<b>OK</b>: play with all of them. You are only asked again when you add another mod like these." + (w > 0 ? "\n<b>Keep only compatible</b>: this mod and the blue ones stay on, all others go off." : "") + "\n<b>Turn this mod off</b>: your other mods stay on.\n<b>Make mod list</b>: writes a file you can send in, so these mods can be tested."); return b.ToString();
        }

        // the whole list also says what the look at the code found
        static string Say(Other o) => string.Join(", ", new[] { o.why, o.state != State.Works && o.listed && o.shared > 0 ? "changes " + o.shared + " of the same functions" : "" }.Where(p => p != ""));
        static string NewerGame { get { try { var now = VersionControl.CurrentMajor + "." + VersionControl.CurrentMinor + "." + VersionControl.CurrentBuild; var _ = Known; return madeWith == "" || madeWith == now ? "" : "This list was made with version " + madeWith + " of the game. Yours is " + now + "."; } catch { return ""; } } }

        // ================================================================ only the compatible ones
        // What stays on: every mod that is known to work, but not one that needs a mod that goes off (it would break without it). A need that wasn't met before doesn't count.
        public static HashSet<string> Keep(List<Other> l, out List<Other> along, IEnumerable<string> mineNeeds = null)
        {
            var was = new HashSet<string>(l.Select(o => o.id), StringComparer.OrdinalIgnoreCase); var on = new HashSet<string>(l.Where(o => o.state == State.Works).Select(o => o.id), StringComparer.OrdinalIgnoreCase); along = new List<Other>(); var must = new HashSet<string>((mineNeeds ?? new string[0]).Where(was.Contains), StringComparer.OrdinalIgnoreCase); on.UnionWith(must);
            for (bool more = true; more;) { more = false; foreach (var o in l) if (on.Contains(o.id) && !must.Contains(o.id) && o.needs.Any(n => n.Any(was.Contains) && !n.Any(on.Contains))) { on.Remove(o.id); along.Add(o); more = true; } } return on;
        }
        static List<string> MineNeeds() { try { return ModsConfig.ActiveModsInLoadOrder.Where(m => m != null && Mine(m.PackageIdNonUnique)).SelectMany(m => m.Dependencies ?? new List<ModDependency>()).Select(d => Plain(d?.packageId)).Where(d => d != null).ToList(); } catch { return new List<string> { "brrainz.harmony" }; } }
        public const string Before = "Before keeping only compatible mods";
        public static string KeepText(List<Other> l, HashSet<string> on, List<Other> along)
        {
            var b = new StringBuilder(); var off = l.Where(o => o.state != State.Works && !on.Contains(o.id)).OrderBy(o => o.name, StringComparer.OrdinalIgnoreCase).ToList(); b.Append(on.Count).Append(on.Count == 1 ? " mod stays on, and this one. " : " mods stay on, and this one. ").Append(l.Count - on.Count).Append(l.Count - on.Count == 1 ? " goes off.\n" : " go off.\n");
            void Part(string title, List<Other> p) { if (p.Count == 0) return; b.Append("\n<b>").Append(title).Append(" (").Append(p.Count).Append(")</b>\n"); foreach (var o in p) b.Append("  - ").Append(o.name).Append('\n'); }
            Part("Not known to work with this mod", off); Part("Compatible, but they need one of those", along.OrderBy(o => o.name, StringComparer.OrdinalIgnoreCase).ToList());
            b.Append("\n<b>A colony that uses one of these mods can break without it.</b> Do this before you start a new colony.\n\nYour list of now is saved first, as \"").Append(Before).Append("\". To get it back, open Mods and load that list."); return b.ToString();
        }
        internal static void AskKeep(bool restart)
        {
            var l = Active(out _); var on = Keep(l, out var along, MineNeeds());
            Find.WindowStack.Add(new Dialog_Known("Keep only compatible mods?", KeepText(l, on, along), ("Cancel", null, true), ("Turn them off" + (restart ? " and restart" : ""), () => KeepOnly(l, on, restart), true)));
        }
        static void KeepOnly(List<Other> l, HashSet<string> on, bool restart)
        {
            try
            {
                // first the list as it is, then the changes: without a saved list nothing is turned off
                var all = ModsConfig.ActiveModsInLoadOrder.Where(m => m != null).ToList(); string path = GenFilePaths.AbsFilePathForModList(Before); GameDataSaveLoader.SaveModList(new ModList { ids = all.Select(m => m.PackageId).ToList(), names = all.Select(m => m.Name).ToList() }, path); if (!File.Exists(path)) throw new Exception("the list of now couldn't be saved");
                foreach (var o in l) if (!on.Contains(o.id)) o.mod.Active = false; ModsConfig.Save(); open?.Close(false); if (restart) ModsConfig.RestartFromChangedMods();
            }
            catch (Exception e) { Log.Warning("[Gone to Plaid] Keeping only the compatible mods: " + e); Messages.Message("Nothing was turned off: " + e.Message, MessageTypeDefOf.RejectInput, false); }
        }

        // a message with as many buttons as are needed in one row (the game's own has room for three)
        sealed class Dialog_Known : Window
        {
            readonly string title, text; readonly (string name, Action act, bool close)[] buttons; Vector2 scroll; float high = -1f, wide = -1f; public override Vector2 InitialSize => new Vector2(Mathf.Min(780f, UI.screenWidth - 20f), Mathf.Min(600f, UI.screenHeight - 20f));
            public Dialog_Known(string title, string text, params (string, Action, bool)[] buttons) { this.title = title; this.text = text; this.buttons = buttons; forcePause = true; absorbInputAroundWindow = true; closeOnAccept = false; closeOnCancel = false; closeOnClickedOutside = false; doCloseX = false; }
            public override void DoWindowContents(Rect r)
            {
                Text.Font = GameFont.Medium; Widgets.Label(new Rect(0f, 0f, r.width, 36f), title); Text.Font = GameFont.Small; var outer = new Rect(0f, 42f, r.width, r.height - 42f - 46f); float w = outer.width - 18f; if (w != wide) { wide = w; high = Text.CalcHeight(text, w); }
                Widgets.BeginScrollView(outer, ref scroll, new Rect(0f, 0f, w, high)); Widgets.Label(new Rect(0f, 0f, w, high), text); Widgets.EndScrollView();
                float gap = 8f, one = (r.width - gap * (buttons.Length - 1)) / buttons.Length; for (int i = 0; i < buttons.Length; i++) { var b = buttons[i]; if (!Widgets.ButtonText(new Rect(i * (one + gap), r.height - 36f, one, 36f), b.name)) continue; if (b.close) Close(); b.act?.Invoke(); return; }
            }
        }

        // Nothing about the person goes into the list: no path, no name of the PC or of an account. A mod that isn't from Steam and isn't known can be somebody's own, with a name in it: it is only counted.
        public static string ListText(List<Other> l, string game, string version, string expansions, string runs, DateTime day)
        {
            var b = new StringBuilder(); bool Named(Other o) => o.steam != "" || o.listed; int left = l.Count(o => !Named(o)); string Tell(Other o) => o.name + "  |  " + o.id + (o.steam != "" ? "  |  Steam " + o.steam : "") + (o.version != "" ? "  |  version " + o.version : "") + (o.code != "" ? "  |  code " + o.code : "") + (o.updated ? "  |  updated since the list was made" : "") + (o.shared > 0 ? "  |  " + o.shared + " of the same functions" : "");
            b.Append("Mod list for WE'VE GONE TO PLAID!!!\r\nMade on ").Append(day.ToString("yyyy-MM-dd")).Append("\r\n\r\nGame: ").Append(game).Append("\r\nThis mod: ").Append(version).Append("\r\nExpansions: ").Append(expansions == "" ? "none" : expansions).Append("\r\nRuns on: ").Append(runs).Append("\r\n");
            b.Append("Other mods: ").Append(l.Count).Append(" (").Append(Count(l, State.Works)).Append(" compatible, ").Append(Count(l, State.Testing)).Append(" in testing, ").Append(Count(l, State.Problem)).Append(" with a known problem, ").Append(Count(l, State.Unknown)).Append(" not tested)\r\n");
            if (left > 0) b.Append("\r\n").Append(left).Append(left == 1 ? " mod isn't from Steam. Its name is left out, because it can be a mod of your own.\r\nWrite here what it is, if you want it tested: \r\n" : " mods aren't from Steam. Their names are left out, because they can be mods of your own.\r\nWrite here what they are, if you want them tested: \r\n");
            void Part(State s, string title) { var p = l.Where(o => o.state == s && Named(o)).OrderBy(o => o.name, StringComparer.OrdinalIgnoreCase).ToList(); if (p.Count == 0) return; b.Append("\r\n== ").Append(title).Append(" ==\r\n"); foreach (var o in p) b.Append(Tell(o)).Append("\r\n"); }
            Part(State.Unknown, "Not tested"); Part(State.Problem, "Known problem"); Part(State.Testing, "In testing");
            b.Append("\r\n== All mods, in the order they load ==\r\n"); int i = 0; foreach (var o in l) { i++; b.Append(i).Append(". ").Append(Named(o) ? Tell(o) : "(not from Steam)").Append("\r\n"); } return b.ToString();
        }
        public static void MakeList()
        {
            try
            {
                var l = Active(out _); string dlc = string.Join(", ", ModsConfig.ActiveModsInLoadOrder.Where(m => m != null && m.Official && !m.IsCoreMod).Select(m => m.Name)); string runs = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription; try { runs += ", " + SystemInfo.graphicsDeviceType; } catch { }
                Directory.CreateDirectory(Bench.Folder); File.WriteAllText(ListPath, ListText(l, "RimWorld " + VersionControl.CurrentVersionStringWithRev, KnownMods.Number, dlc, runs, DateTime.Now), new UTF8Encoding(true));
                Find.WindowStack.Add(new Dialog_MessageBox("Your mod list is ready:\n\n" + GoneToPlaid.Shown.Path(ListPath) + "\n\nIt has the names of your mods, their Steam numbers and the versions of the game and of this mod. Nothing about you or your PC is in it. Look through it before you send it.\n\nTo send it in, open the page of this mod and drag the file into the box there. You need a GitHub account for that.",
                    "Close".Translate(), null, "Open the folder", () => Application.OpenURL(Bench.Folder), "Mod list") { buttonCText = "Open the page", buttonCAction = () => Application.OpenURL(Page), buttonCClose = false });
            }
            catch (Exception e) { Log.Warning("[Gone to Plaid] The mod list couldn't be written: " + e); Messages.Message("The mod list couldn't be written: " + e.Message, MessageTypeDefOf.RejectInput, false); }
        }

        // ================================================================ when it is said
        static bool Testing => Bench.Running || Night.Active || BenchQueue.AnyPending();
        static Dialog_Known open;
        // the mods page asks for the restart itself, so there only the switch is turned
        static void Tell(bool restart)
        {
            var S = PlaidMod.Settings; if (!S.tellMods || Testing) return; if (open != null && open.IsOpen) return; var l = Active(out bool mine); if (!mine || New(l, S.toldMods).Count == 0) return;
            open = new Dialog_Known("WE'VE GONE TO PLAID!!! (beta)", Message(l), Buttons(l, restart));
            Find.WindowStack.Add(open);
        }
        // (nothing to keep while no mod counts as compatible: then there is no button for it)
        // for the settings: how many of each, in their colours (looked at anew every few seconds), and the whole list
        static string line = ""; static int lineAt; static bool works; static void Look() { if (line != "" && Environment.TickCount - lineAt < 5000) return; lineAt = Environment.TickCount; try { var l = Active(out _); works = Count(l, State.Works) > 0; line = "Your other mods: " + string.Join(", ", new[] { (State.Problem, "not compatible"), (State.Unknown, "not tested"), (State.Testing, "in testing"), (State.Works, "compatible") }.Where(p => Count(l, p.Item1) > 0).Select(p => In(p.Item1, Count(l, p.Item1) + " " + p.Item2))); } catch (Exception e) { line = "Your other mods: " + e.Message; } }
        public static string Line { get { Look(); return line; } } public static bool AnyCompatible { get { Look(); return works; } }
        public static void ShowAll() => Find.WindowStack.Add(new Dialog_Known("Your other mods", Message(Active(out _), true), ("Close", null, true)));
        static (string, Action, bool)[] Buttons(List<Other> l, bool restart)
        {
            var b = new List<(string, Action, bool)> { ("Turn this mod off", () => TurnOff(restart), true) }; if (Count(l, State.Works) > 0) b.Add(("Keep only compatible", () => AskKeep(restart), false)); b.Add(("Make mod list", MakeList, false));
            b.Add(("OK", () => { var S = PlaidMod.Settings; foreach (var id in New(l, S.toldMods)) S.toldMods.Add(id); S.Write(); }, true)); return b.ToArray();
        }
        static void TurnOff(bool restart) { foreach (var m in ModsConfig.ActiveModsInLoadOrder.Where(m => m != null && Mine(m.PackageIdNonUnique)).ToList()) m.Active = false; ModsConfig.Save(); if (restart) ModsConfig.RestartFromChangedMods(); }

        static bool put;
        public static void AtMenu()
        {
            try
            {
                shared = null; running = null; line = ""; if (!put) { put = true; new Harmony(Id).Patch(AccessTools.DeclaredMethod(typeof(Page_ModsConfig), nameof(Page_ModsConfig.PostClose)), postfix: new HarmonyMethod(AccessTools.Method(typeof(KnownMods), nameof(MenuClosed)))); }
                Tell(true); if (Problem != "") Log.Warning("[Gone to Plaid] The list of known mods couldn't be read: " + Problem);
            }
            catch (Exception e) { Log.Warning("[Gone to Plaid] Telling about other mods: " + e); }
        }
        static void MenuClosed() { try { Tell(false); } catch (Exception e) { Log.Warning("[Gone to Plaid] Telling about other mods: " + e); } }
    }
}
