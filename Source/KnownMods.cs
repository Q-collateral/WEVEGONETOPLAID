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
        public sealed class Other { public string id, name, steam, why = ""; public State state; public List<string[]> needs = new List<string[]>(); public ModMetaData mod; }
        public const string Page = "https://github.com/Q-collateral/WEVEGONETOPLAID/issues/new?template=mod_list.yml", Id = "wevegone.toplaid.known";
        // 0.9.4, or 0.9.4.1 when there is a fourth number
        public static string Number { get { var v = typeof(KnownMods).Assembly.GetName().Version; return v.ToString(v.Revision > 0 ? 4 : 3); } }
        const int Shown = 30;
        // blue: compatible; yellow: in testing; red: not tested, or not compatible
        const string Blue = "#5AAFFF", Yellow = "#FFD84A", Red = "#FF6060"; public static string ColourOf(State s) => s == State.Works ? Blue : s == State.Testing ? Yellow : Red;
        public static string In(State s, string text) => "<color=" + ColourOf(s) + ">" + text + "</color>";
        static Dictionary<string, (State state, string why)> known; public static string Problem = "";
        public static string ListPath => Path.Combine(Bench.Folder, "ModList.txt");
        static string FilePath => Path.Combine(PlaidMod.Instance.Content.RootDir, "KnownMods.txt");

        // C = works beside this mod, T = in testing, X = a known problem. Then the mod's id, its name and, for X, what the problem is; tabs in between
        public static Dictionary<string, (State state, string why)> Read(IEnumerable<string> lines)
        {
            var d = new Dictionary<string, (State, string)>(StringComparer.OrdinalIgnoreCase); foreach (var line in lines)
            {
                var c = line.Split('\t'); if (c.Length < 2 || c[0].Length != 1 || c[1].Trim() == "") continue; State s; switch (c[0][0]) { case 'C': s = State.Works; break; case 'T': s = State.Testing; break; case 'X': s = State.Problem; break; default: continue; }
                d[c[1].Trim()] = (s, c.Length > 3 ? c[3].Trim() : "");
            }
            return d;
        }
        static Dictionary<string, (State state, string why)> Known { get { if (known != null) return known; try { return known = Read(File.ReadAllLines(FilePath)); } catch (Exception e) { Problem = e.Message; return known = Read(new string[0]); } } }

        // the same mod can be there twice, from Steam and as a folder of one's own: the game then puts "_steam" behind one of the ids
        static string Plain(string id) => id != null && id.EndsWith("_steam", StringComparison.OrdinalIgnoreCase) ? id.Substring(0, id.Length - 6) : id;
        static bool Mine(string id) => Plain(id).StartsWith("wevegone.toplaid", StringComparison.OrdinalIgnoreCase);
        public static State StateOf(string id, Dictionary<string, (State state, string why)> k, out string why) { if (k.TryGetValue(Plain(id), out var v)) { why = v.why; return v.state; } why = ""; return State.Unknown; }

        // the mods that are switched on, in the order they load, without the game's own parts and this mod
        public static List<Other> Active(out bool mine)
        {
            mine = false; var l = new List<Other>(); foreach (var m in ModsConfig.ActiveModsInLoadOrder)
            {
                if (m == null || m.Official) continue; string id = m.PackageIdNonUnique; if (Mine(id)) { mine = true; continue; } string steam = ""; try { steam = SteamNo(steamId?.Invoke(m, null)?.ToString()); } catch { }
                var s = StateOf(id, Known, out var why); var o = new Other { id = Plain(id), name = Clean(m.Name), steam = steam, state = s, why = why, mod = m }; try { if (m.Dependencies != null) foreach (var d in m.Dependencies) if (d?.packageId != null) o.needs.Add(new[] { d.packageId }.Concat(d.alternativePackageIds ?? new List<string>()).Select(Plain).ToArray()); } catch { } l.Add(o);
            }
            return l;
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
            int w = Count(l, State.Works); string N(int n, State s, string one, string many) => In(s, n + " " + (n == 1 ? one : many)); var parts = new List<string>(); if (w > 0) parts.Add(N(w, State.Works, "is compatible", "are compatible")); if (t > 0) parts.Add(N(t, State.Testing, "is in testing", "are in testing")); if (u > 0) parts.Add(N(u, State.Unknown, "is not tested", "are not tested")); if (x > 0) parts.Add(N(x, State.Problem, "is not compatible", "are not compatible"));
            b.Append("This mod is a beta. Of your ").Append(l.Count).Append(l.Count == 1 ? " other mod: " : " other mods: ").Append(string.Join(", ", parts)).Append(".\n").Append(In(State.Works, "Blue: compatible")).Append("   ").Append(In(State.Testing, "Yellow: in testing, problems are possible")).Append("   ").Append(In(State.Unknown, "Red: not tested or not compatible")); b.Append("\n\nBack up your saves before you play.\n");
            void Part(State s, string title) { var p = l.Where(o => o.state == s).OrderBy(o => o.name, StringComparer.OrdinalIgnoreCase).ToList(); if (p.Count == 0) return; b.Append("\n<b>").Append(In(s, title + " (" + p.Count + ")")).Append("</b>\n"); int most = everything ? int.MaxValue : Shown; foreach (var o in p.Take(most)) { b.Append("  - ").Append(In(s, o.name)); if (o.why != "") b.Append(": ").Append(o.why); b.Append('\n'); } if (p.Count > most) b.Append("  and ").Append(p.Count - Shown).Append(" more: they are all in the mod list\n"); }
            Part(State.Problem, "Not compatible"); Part(State.Unknown, "Not tested"); Part(State.Testing, "In testing"); Part(State.Works, "Compatible");
            if (everything) return b.ToString(); b.Append("\n<b>OK</b>: play with all of them. You are only asked again when you add another mod like these." + (w > 0 ? "\n<b>Keep only compatible</b>: this mod and the blue ones stay on, all others go off." : "") + "\n<b>Turn this mod off</b>: your other mods stay on.\n<b>Make mod list</b>: writes a file you can send in, so these mods can be tested."); return b.ToString();
        }

        // ================================================================ only the compatible ones
        // What stays on: every mod that is known to work, but not one that needs a mod that goes off (it would break without it). A need that wasn't met before doesn't count.
        public static HashSet<string> Keep(List<Other> l, out List<Other> along)
        {
            var was = new HashSet<string>(l.Select(o => o.id), StringComparer.OrdinalIgnoreCase); var on = new HashSet<string>(l.Where(o => o.state == State.Works).Select(o => o.id), StringComparer.OrdinalIgnoreCase); along = new List<Other>();
            for (bool more = true; more;) { more = false; foreach (var o in l) if (on.Contains(o.id) && o.needs.Any(n => n.Any(was.Contains) && !n.Any(on.Contains))) { on.Remove(o.id); along.Add(o); more = true; } } return on;
        }
        public const string Before = "Before keeping only compatible mods";
        public static string KeepText(List<Other> l, HashSet<string> on, List<Other> along)
        {
            var b = new StringBuilder(); var off = l.Where(o => o.state != State.Works).OrderBy(o => o.name, StringComparer.OrdinalIgnoreCase).ToList(); b.Append(on.Count).Append(on.Count == 1 ? " mod stays on, and this one. " : " mods stay on, and this one. ").Append(l.Count - on.Count).Append(l.Count - on.Count == 1 ? " goes off.\n" : " go off.\n");
            void Part(string title, List<Other> p) { if (p.Count == 0) return; b.Append("\n<b>").Append(title).Append(" (").Append(p.Count).Append(")</b>\n"); foreach (var o in p) b.Append("  - ").Append(o.name).Append('\n'); }
            Part("Not known to work with this mod", off); Part("Compatible, but they need one of those", along.OrderBy(o => o.name, StringComparer.OrdinalIgnoreCase).ToList());
            b.Append("\n<b>A colony that uses one of these mods can break without it.</b> Do this before you start a new colony.\n\nYour list of now is saved first, as \"").Append(Before).Append("\". To get it back, open Mods and load that list."); return b.ToString();
        }
        internal static void AskKeep(bool restart)
        {
            var l = Active(out _); var on = Keep(l, out var along);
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
            var b = new StringBuilder(); bool Named(Other o) => o.steam != "" || o.state != State.Unknown; int left = l.Count(o => !Named(o)); string Say(Other o) => o.name + "  |  " + o.id + (o.steam != "" ? "  |  Steam " + o.steam : "");
            b.Append("Mod list for WE'VE GONE TO PLAID!!!\r\nMade on ").Append(day.ToString("yyyy-MM-dd")).Append("\r\n\r\nGame: ").Append(game).Append("\r\nThis mod: ").Append(version).Append("\r\nExpansions: ").Append(expansions == "" ? "none" : expansions).Append("\r\nRuns on: ").Append(runs).Append("\r\n");
            b.Append("Other mods: ").Append(l.Count).Append(" (").Append(Count(l, State.Works)).Append(" compatible, ").Append(Count(l, State.Testing)).Append(" in testing, ").Append(Count(l, State.Problem)).Append(" with a known problem, ").Append(Count(l, State.Unknown)).Append(" not tested)\r\n");
            if (left > 0) b.Append("\r\n").Append(left).Append(left == 1 ? " mod isn't from Steam. Its name is left out, because it can be a mod of your own.\r\nWrite here what it is, if you want it tested: \r\n" : " mods aren't from Steam. Their names are left out, because they can be mods of your own.\r\nWrite here what they are, if you want them tested: \r\n");
            void Part(State s, string title) { var p = l.Where(o => o.state == s && Named(o)).OrderBy(o => o.name, StringComparer.OrdinalIgnoreCase).ToList(); if (p.Count == 0) return; b.Append("\r\n== ").Append(title).Append(" ==\r\n"); foreach (var o in p) b.Append(Say(o)).Append("\r\n"); }
            Part(State.Unknown, "Not tested"); Part(State.Problem, "Known problem"); Part(State.Testing, "In testing");
            b.Append("\r\n== All mods, in the order they load ==\r\n"); int i = 0; foreach (var o in l) { i++; b.Append(i).Append(". ").Append(Named(o) ? Say(o) : "(not from Steam)").Append("\r\n"); } return b.ToString();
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
        static string line = ""; static int lineAt; static bool works; static void Look() { if (line != "" && Environment.TickCount - lineAt < 5000) return; lineAt = Environment.TickCount; try { var l = Active(out _); works = Count(l, State.Works) > 0; line = "Your other mods: " + string.Join(", ", new[] { (State.Works, "compatible"), (State.Testing, "in testing"), (State.Unknown, "not tested"), (State.Problem, "not compatible") }.Where(p => Count(l, p.Item1) > 0).Select(p => In(p.Item1, Count(l, p.Item1) + " " + p.Item2))); } catch (Exception e) { line = "Your other mods: " + e.Message; } }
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
                if (!put) { put = true; new Harmony(Id).Patch(AccessTools.DeclaredMethod(typeof(Page_ModsConfig), nameof(Page_ModsConfig.PostClose)), postfix: new HarmonyMethod(AccessTools.Method(typeof(KnownMods), nameof(MenuClosed)))); }
                Tell(true); if (Problem != "") Log.Warning("[Gone to Plaid] The list of known mods couldn't be read: " + Problem);
            }
            catch (Exception e) { Log.Warning("[Gone to Plaid] Telling about other mods: " + e); }
        }
        static void MenuClosed() { try { Tell(false); } catch (Exception e) { Log.Warning("[Gone to Plaid] Telling about other mods: " + e); } }
    }
}
