using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace GoneToPlaid.Benchmark
{
    // A summary of every test, with everything that was measured, made right after the test and never picked over. For each test two files: one to read (settings, outcome, every report word
    // for word, and of every table either all rows or, for long ones, what each column was like), and one with every single number and what it is called. The numbers of all tests have the
    // same names, so they can be laid side by side. The files a test leaves behind stay where they are. Knows nothing of the game: the same code goes through old folders outside of it.
    public static class TestArchive
    {
        const int WholeTable = 80, EveryCell = 400; static readonly CultureInfo I = CultureInfo.InvariantCulture;
        static readonly Regex number = new Regex(@"(?<![\w.])[-+]?\d[\d,]*(?:\.\d+)?(?:[eE][-+]?\d+)?", RegexOptions.Compiled), head = new Regex(@"^={8,}\s*(.+?)\s*=*$", RegexOptions.Compiled), when = new Regex(@"(20\d\d-\d\d-\d\d)[ _T](\d\d):?(\d\d)", RegexOptions.Compiled);
        public static Func<string, string> Place;      // (what a folder is called on the PC, when the files are looked at somewhere else)
        public sealed class Entry { public string run, test, kind, date, line, outcome, results, folder; public int files; public long bytes; public int numbers; }
        public sealed class Numbers { public readonly StringBuilder s = new StringBuilder(); public int n; string id; public Numbers(string id) { this.id = id; } public void Add(string file, string what, string name, double v) { n++; s.Append(id).Append('\t').Append(file).Append('\t').Append(Clean(what)).Append('\t').Append(Clean(name)).Append('\t').Append(v.ToString("R", I)).Append('\n'); } }
        public const string NumbersHead = "test\tfile\twhat\tname\tvalue\n", IndexHead = "date\trun\ttest\tkind\toutcome\tsettings\tresults\tfiles\tbytes\tnumbers\tfolder\n";
        static string Clean(string s) => s == null ? "" : (s.Length > 220 ? s.Substring(0, 220) : s).Replace('\t', ' ').Replace('\n', ' ').Replace('\r', ' ').Trim();
        static string Cell(string s) => (s ?? "").Replace("|", "\\|").Replace("\n", " ").Trim();
        static bool Num(string s, out double v) { v = 0; if (string.IsNullOrWhiteSpace(s)) return false; s = s.Trim(); return double.TryParse(s, NumberStyles.Float | NumberStyles.AllowThousands, I, out v) && !double.IsNaN(v) && !double.IsInfinity(v); }
        static string N(double v) => Math.Abs(v) >= 1e15 ? v.ToString("0.###e0", I) : v == Math.Floor(v) ? v.ToString("#,0", I) : Math.Abs(v) >= 100 ? v.ToString("#,0.#", I) : v.ToString("0.####", I);
        static string Read(string f) { using var s = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); using var r = new StreamReader(s, Encoding.UTF8, true); return r.ReadToEnd().Replace("\r\n", "\n"); }
        static string Short(string s) => s.Length <= 32 ? s : s.Substring(0, 32).Trim();
        static string Safe(string s) { var b = new StringBuilder(); foreach (char c in s) b.Append(char.IsLetterOrDigit(c) || c == '-' || c == '_' || c == '.' ? c : '_'); return b.Length > 90 ? b.ToString(0, 90) : b.ToString(); }

        // ---------------------------------------------------------------- one table
        static void Table(string file, string text, StringBuilder md, Numbers nums, bool brief)
        {
            var rows = text.Split('\n').Where(l => l.Length > 0).Select(l => l.Split('\t')).ToList(); if (rows.Count == 0) { md.Append("(empty)\n\n"); return; } int cols = rows.Max(r => r.Length); bool headed = rows[0].Length > 1 && !rows[0].Any(c => Num(c, out _)) || rows.Count > 1 && rows[0].Count(c => Num(c, out _)) == 0; var names = headed ? rows[0] : Enumerable.Range(1, cols).Select(k => "column " + k).ToArray(); if (names.Length < cols) names = names.Concat(Enumerable.Range(names.Length + 1, cols - names.Length).Select(k => "column " + k)).ToArray(); var data = headed ? rows.Skip(1).ToList() : rows; string At(string[] r, int c) => c < r.Length ? r[c] : "";
            // what a row is called: its first words, or its first number
            var words = Enumerable.Range(0, cols).Where(c => data.Take(200).Count(r => At(r, c) != "" && !Num(At(r, c), out _)) * 2 > Math.Min(200, data.Count)).Take(2).ToArray(); string Row(string[] r, int i) => words.Length > 0 ? string.Join(" ", words.Select(c => At(r, c))) : At(r, 0) != "" ? names[0] + " " + At(r, 0) : "row " + (i + 1);
            bool all = data.Count <= WholeTable && !brief; md.Append($"{data.Count:N0} rows, {cols} columns.\n\n"); if (data.Count == 0) { md.Append("| " + string.Join(" | ", names.Select(Cell)) + " |\n|" + string.Concat(Enumerable.Repeat("---|", cols)) + "\n\n"); return; }
            if (all) { md.Append("| " + string.Join(" | ", names.Select(Cell)) + " |\n|" + string.Concat(Enumerable.Repeat("---|", cols)) + "\n"); foreach (var r in data) md.Append("| " + string.Join(" | ", Enumerable.Range(0, cols).Select(c => Cell(At(r, c)))) + " |\n"); md.Append('\n'); }
            var each = data.Count <= EveryCell; if (each) for (int i = 0; i < data.Count; i++) { string row = Row(data[i], i); for (int c = 0; c < cols; c++) if (Num(At(data[i], c), out double v) && !words.Contains(c)) nums.Add(file, row, names[c], v); }
            if (data.Count < 3 && all) return; var st = new StringBuilder(); var tx = new StringBuilder(); for (int c = 0; c < cols; c++)
            {
                var v = new List<double>(); int empty = 0; var count = new Dictionary<string, int>(); foreach (var r in data) { string s = At(r, c); if (s == "") { empty++; continue; } if (Num(s, out double d)) v.Add(d); else { string k = s.Length > 80 ? s.Substring(0, 80) : s; count[k] = count.TryGetValue(k, out int n) ? n + 1 : 1; } }
                if (v.Count > 0 && v.Count * 2 >= data.Count - empty) { double first = v[0], last = v[v.Count - 1], sum = v.Sum(); v.Sort(); double Q(double q) => v[(int)Math.Min(v.Count - 1, Math.Floor(q * v.Count))]; st.Append($"| {Cell(names[c])} | {v.Count:N0} | {N(first)} | {N(last)} | {N(v[0])} | {N(Q(.05))} | {N(Q(.5))} | {N(sum / v.Count)} | {N(Q(.95))} | {N(Q(.99))} | {N(v[v.Count - 1])} | {N(sum)} |\n"); foreach (var (k, x) in new[] { ("count", (double)v.Count), ("first", first), ("last", last), ("lowest", v[0]), ("5%", Q(.05)), ("middle", Q(.5)), ("average", sum / v.Count), ("95%", Q(.95)), ("99%", Q(.99)), ("highest", v[v.Count - 1]), ("sum", sum) }) nums.Add(file, "column " + names[c], k, x); }
                else if (count.Count > 0) { var top = count.OrderByDescending(x => x.Value).ThenBy(x => x.Key, StringComparer.Ordinal).ToList(); tx.Append($"| {Cell(names[c])} | {count.Count:N0} | {Cell(string.Join(", ", top.Take(40).Select(x => x.Key + (x.Value > 1 ? " ×" + x.Value : ""))))}{(top.Count > 40 ? $", and {top.Count - 40:N0} more" : "")} |\n"); nums.Add(file, "column " + names[c], "different values", count.Count); if (count.Count <= 200) foreach (var x in top) nums.Add(file, "column " + names[c], "times: " + x.Key, x.Value); }
            }
            if (st.Length > 0) md.Append("| Column | Count | First | Last | Lowest | 5% | Middle | Average | 95% | 99% | Highest | Sum |\n|---|---|---|---|---|---|---|---|---|---|---|---|\n").Append(st).Append('\n'); if (tx.Length > 0) md.Append("| Column | Different values | How often each |\n|---|---|---|\n").Append(tx).Append('\n');
            if (!all && data.Count > WholeTable) md.Append($"All {data.Count:N0} rows are in the file itself.\n\n");
        }

        // ---------------------------------------------------------------- one text: word for word, and every number in it by the words around it
        static void Text(string file, string text, StringBuilder md, Numbers nums)
        {
            md.Append("~~~~text\n").Append(text.TrimEnd('\n')).Append("\n~~~~\n\n"); Count(file, text, nums);
        }
        static void Count(string file, string text, Numbers nums)
        {
            string part = ""; var seen = new Dictionary<string, int>(); foreach (var raw in text.Split('\n'))
            {
                string l = raw.Trim(); if (l.Length == 0) continue; var m = number.Matches(l); if (m.Count == 0) { if (l.EndsWith(":") || l.StartsWith("=") || l.StartsWith("#") || l.StartsWith("---")) part = l.Trim('=', '#', '-', ' ', ':'); continue; }
                string key = number.Replace(l, "#"); if (l.StartsWith("at ") || l.StartsWith("---> ")) continue; if (key.Length > 90) key = key.Substring(0, 90); string what = part == "" ? key : (part.Length > 50 ? part.Substring(0, 50) : part) + " > " + key; int again = seen.TryGetValue(what, out int n) ? n + 1 : 1; seen[what] = again; if (again > 1) what += " (" + again + ")";
                for (int k = 0; k < m.Count; k++) { if (!Num(m[k].Value, out double v)) continue; int e = m[k].Index + m[k].Length; int from = k == 0 ? 0 : m[k - 1].Index + m[k - 1].Length; string before = l.Substring(from, m[k].Index - from), after = l.Substring(e, (k + 1 < m.Count ? m[k + 1].Index : l.Length) - e); if (before.Length > 34) before = before.Substring(before.Length - 34); if (after.Length > 12) after = after.Substring(0, 12); nums.Add(file, what, (k + 1) + ": " + before.Trim() + " # " + after.Trim(), v); }
            }
        }
        // the game's log: which errors and warnings, how often each
        static void GameLog(string file, string text, StringBuilder md, Numbers nums)
        {
            var kinds = new Dictionary<string, int>(); int lines = 0, bad = 0; foreach (var raw in text.Split('\n')) { lines++; string l = raw.Trim(); if (l.Length == 0 || l.StartsWith("at ")) continue; bool e = l.IndexOf("exception", StringComparison.OrdinalIgnoreCase) >= 0 || l.IndexOf(" ERROR", StringComparison.Ordinal) >= 0 || l.StartsWith("Error") || l.IndexOf(" WARN", StringComparison.Ordinal) >= 0; if (!e) continue; bad++; string k = number.Replace(Regex.Replace(l, @"^20\d\d-\d\d-\d\d [\d:.]+\s*", ""), "#"); if (k.Length > 180) k = k.Substring(0, 180); kinds[k] = kinds.TryGetValue(k, out int n) ? n + 1 : 1; }
            md.Append($"{lines:N0} lines; {bad:N0} of them errors and warnings, {kinds.Count:N0} different ones.\n\n"); nums.Add(file, "the game's log", "lines", lines); nums.Add(file, "the game's log", "errors and warnings", bad); if (kinds.Count > 0) { md.Append("| How often | Error or warning |\n|---|---|\n"); foreach (var x in kinds.OrderByDescending(x => x.Value)) { md.Append($"| {x.Value:N0} | {Cell(x.Key)} |\n"); nums.Add(file, "the game's log", "times: " + x.Key, x.Value); } md.Append('\n'); }
        }
        static void One(string path, string name, StringBuilder md, Numbers nums, bool brief)
        {
            string ext = Path.GetExtension(path).ToLowerInvariant(); long size = new FileInfo(path).Length; md.Append($"### {name}\n\n"); if (ext != ".tsv" && ext != ".txt" && ext != ".log" && ext != ".csv" && ext != ".md") { md.Append($"{size:N0} bytes, not a text.\n\n"); nums.Add(name, "size of the file", "bytes", size); return; } if (size > 60L << 20) { md.Append($"{size:N0} bytes, too large to be read here.\n\n"); return; }
            string t = Read(path); if (t.Length > 0 && t[0] == '\uFEFF') t = t.Substring(1); string fn = Path.GetFileName(path); if (fn.Contains("Player") && ext == ".log" || fn.StartsWith("until_")) GameLog(name, t, md, nums); else if (fn.IndexOf("eport", StringComparison.Ordinal) >= 0 && Parts(t).Take(2).Count() > 1) { var parts = Parts(t).Select(x => x.title).ToList(); md.Append($"A report with {parts.Count:N0} parts. Each has a page of its own, under the benchmarks or the starts of the game:\n\n"); foreach (var x in parts) md.Append("- " + Cell(x) + "\n"); md.Append('\n'); } else if (ext == ".tsv") Table(name, t, md, nums, brief); else if (ext == ".csv") Table(name, t.Replace(',', '\t'), md, nums, brief); else Text(name, t, md, nums);
        }

        // ---------------------------------------------------------------- a folder with what one test left
        public static Entry Folder(string dir, string run, string test, string to, string line = null, string outcome = null, string results = null, Func<string, bool> only = null, string date = null, string kind = "test")
        {
            var e = new Entry { run = run, test = test, kind = kind, folder = Place == null ? dir : Place(dir), line = line ?? "", outcome = outcome ?? "", results = results ?? "" }; var files = Directory.GetFiles(dir, "*", only == null ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly).Where(f => only == null || only(f)).OrderBy(f => Rank(f)).ThenBy(f => f, StringComparer.Ordinal).ToList(); if (files.Count == 0) return null; e.files = files.Count; e.bytes = files.Sum(f => new FileInfo(f).Length); e.date = date ?? File.GetLastWriteTime(files[0]).ToString("yyyy-MM-dd HH:mm");
            var nums = new Numbers(run + "/" + test); var body = new StringBuilder(); foreach (var f in files) { string rel = Path.GetRelativePath(dir, f).Replace('\\', '/'); try { One(f, rel, body, nums, files.Count > 40); } catch (Exception x) { body.Append($"(couldn't be read: {x.Message})\n\n"); } }
            Write(e, body, nums, to); return e;
        }
        static int Rank(string f) { string n = Path.GetFileName(f); return n == "summary.txt" ? 0 : n == "making.txt" ? 1 : n.EndsWith(".txt") ? 2 : n.StartsWith("Player") || n.EndsWith(".log") ? 5 : n.StartsWith("snap_") ? 4 : 3; }
        static readonly HashSet<string> made = new HashSet<string>();
        // one part of a long report
        public static Entry Part(string title, string text, string run, string kind, string to, string source, int no)
        {
            var d = when.Match(title); string date = d.Success ? $"{d.Groups[1].Value} {d.Groups[2].Value}:{d.Groups[3].Value}" : ""; var e = new Entry { run = run, test = Safe((date == "" ? no.ToString("000") : date.Substring(5).Replace(" ", "_").Replace(":", "")) + "_" + Short(Regex.Replace(title, @"20\d\d-\d\d-\d\d( \d\d:\d\d(:\d\d)?)?[,:]?.*$", "").Trim())), kind = kind, date = date, line = title, outcome = "", results = Regex.Replace(title, @"^.*?20\d\d-\d\d-\d\d( \d\d:\d\d(:\d\d)?)?\s*[,:]?\s*", ""), folder = source, files = 1, bytes = text.Length }; { string first = e.test; for (int k = 2; !made.Add(run + "/" + e.test); k++) e.test = first + "_" + k; } var nums = new Numbers(run + "/" + e.test); var body = new StringBuilder(); body.Append("### The whole report\n\n"); Text(kind, text, body, nums); Write(e, body, nums, to); return e;
        }
        public static IEnumerable<(string title, string text)> Parts(string text) { string title = null; var b = new StringBuilder(); foreach (var l in text.Split('\n')) { var m = head.Match(l); if (m.Success && l.StartsWith("=====")) { if (title != null) yield return (title, b.ToString()); title = m.Groups[1].Value.Trim(' ', '='); b.Clear(); } if (title != null) b.Append(l).Append('\n'); } if (title != null) yield return (title, b.ToString()); }

        static void Write(Entry e, StringBuilder body, Numbers nums, string to)
        {
            e.numbers = nums.n; var md = new StringBuilder(); md.Append($"# {e.test}\n\n| | |\n|---|---|\n| Run | {Cell(e.run)} |\n| Date | {e.date} |\n| Kind | {e.kind} |\n"); if (e.outcome != "") md.Append($"| Outcome | {Cell(e.outcome)} |\n"); if (e.results != "") md.Append($"| In short | {Cell(e.results)} |\n"); md.Append($"| Files | {e.files:N0}, {e.bytes:N0} bytes |\n| Numbers in it | {e.numbers:N0}, each in `{Safe(e.test)}.tsv` |\n| Left in | `{e.folder}` |\n\n"); if (e.line != "") { md.Append("**Settings**\n\n~~~~text\n" + e.line + "\n~~~~\n\n"); var a = e.line.Split(' ').Where(w => w.IndexOf('=') > 0).Select(w => w.Split(new[] { '=' }, 2)).ToList(); if (a.Count > 0) md.Append("| Setting | Value |\n|---|---|\n" + string.Concat(a.Select(x => $"| {Cell(x[0])} | {Cell(x[1])} |\n")) + "\n"); foreach (var x in a) if (Num(x[1], out double v)) nums.Add("settings", x[0], "value", v); }
            md.Append("## Everything it left\n\n").Append(body); string dir = Path.Combine(to, "tests", Safe(e.run)); Directory.CreateDirectory(dir); File.WriteAllText(Path.Combine(dir, Safe(e.test) + ".md"), md.ToString()); File.WriteAllText(Path.Combine(dir, Safe(e.test) + ".tsv"), NumbersHead + nums.s);
        }

        // ---------------------------------------------------------------- the list of all tests
        static string Line(Entry e) => string.Join("\t", new[] { e.date, e.run, e.test, e.kind, e.outcome, e.line, e.results, e.files.ToString(), e.bytes.ToString(), e.numbers.ToString(), e.folder }.Select(x => (x ?? "").Replace('\t', ' ').Replace('\n', ' ').Replace("\r", ""))) + "\n";
        public static void Index(string to, IEnumerable<Entry> more)
        {
            Directory.CreateDirectory(to); string f = Path.Combine(to, "INDEX.tsv"); var rows = new Dictionary<string, string[]>(); if (File.Exists(f)) foreach (var l in Read(f).Split('\n').Skip(1)) { var c = l.Split('\t'); if (c.Length >= 11) rows[c[1] + "\t" + c[2]] = c; } foreach (var e in more) if (e != null) rows[e.run + "\t" + e.test] = Line(e).TrimEnd('\n').Split('\t'); var all = rows.Values.OrderBy(c => c[0] == "" ? c[1] : c[0], StringComparer.Ordinal).ThenBy(c => c[2], StringComparer.Ordinal).ToList(); File.WriteAllText(f, IndexHead + string.Concat(all.Select(c => string.Join("\t", c) + "\n")));
            var md = new StringBuilder($"# All tests\n\n{all.Count:N0} tests, {all.Sum(c => long.TryParse(c[9], out long n) ? n : 0):N0} numbers, {all.Sum(c => long.TryParse(c[8], out long n) ? n : 0) / 1048576:N0} MB of result files. Made by the mod after every test; nothing is left out or chosen. The newest are at the end.\n\n- **One file per test** in `tests`, with everything it left: settings, reports word for word, tables.\n- **Every number** of a test in the `.tsv` beside it, and of all tests together in `ALL_NUMBERS.tsv`, under the same names, so tests can be laid side by side.\n- **The files of the test itself** stay in the folder named in the last column of `INDEX.tsv`.\n"); foreach (var g in all.GroupBy(c => c[1])) { md.Append($"\n## {g.Key}\n\n| Date | Test | Outcome | In short | Numbers |\n|---|---|---|---|---|\n"); foreach (var c in g) md.Append($"| {c[0]} | [{Cell(c[2])}](tests/{Safe(c[1])}/{Safe(c[2])}.md) | {Cell(c[4])} | {Cell(c[6].Length > 260 ? c[6].Substring(0, 260) + " …" : c[6])} | {(long.TryParse(c[9], out long n) ? n.ToString("N0", I) : c[9])} |\n"); } File.WriteAllText(Path.Combine(to, "INDEX.md"), md.ToString());
        }
        public static void Together(string to) { using var w = new StreamWriter(Path.Combine(to, "ALL_NUMBERS.tsv"), false, new UTF8Encoding(false)); w.Write(NumbersHead); foreach (var f in Directory.GetFiles(Path.Combine(to, "tests"), "*.tsv", SearchOption.AllDirectories).OrderBy(x => x, StringComparer.Ordinal)) { bool first = true; foreach (var l in File.ReadLines(f)) { if (first) { first = false; continue; } w.Write(l); w.Write('\n'); } } }

        // ---------------------------------------------------------------- a whole night run: its results.tsv says how each test went
        public static List<Entry> Night(string dir, string to)
        {
            string run = Path.GetFileName(dir.TrimEnd('/', '\\')); var said = new List<string[]>(); string res = Path.Combine(dir, "results.tsv"); if (File.Exists(res)) said = Read(res).Split('\n').Select(l => l.Split('\t')).Where(c => c.Length >= 3 && c[2].StartsWith("night")).ToList(); string NameOf(string line) { var m = Regex.Match(line, @"\bname=(\S+)"); return m.Success ? m.Groups[1].Value : line.Split(' ').ElementAtOrDefault(1) ?? ""; } var times = new Dictionary<string, int>(); var by = new Dictionary<string, string[]>(); foreach (var c in said) { string n = NameOf(c[2]); int k = times[n] = times.TryGetValue(n, out int q) ? q + 1 : 1; by[k == 1 ? n : n + "_" + k] = c; }
            var l2 = new List<Entry>(); foreach (var d in Directory.GetDirectories(dir).OrderBy(x => x, StringComparer.Ordinal)) { string n = Path.GetFileName(d); by.TryGetValue(n, out var c); string outcome = c == null ? "" : (c[1] + (c.Length > 3 && c[3] != "" ? ": " + c[3] : "")), results = c == null ? "" : string.Join("; ", c.Skip(4).Where(x => x != "")); string at = c != null && Regex.IsMatch(c[0], @"^\d\d-\d\d \d\d:\d\d$") ? run.Substring(0, 5) + c[0] : null; var e = Folder(d, run, n, to, c?[2], outcome, results, null, at, n == "logs" || n == "report" ? n : "test"); if (e != null) l2.Add(e); }
            bool Print(string f) => Path.GetFileName(f).StartsWith("print_") || Path.GetFileName(f).StartsWith("steps_"); l2.Add(Folder(dir, run, "maps as numbers", to, null, null, null, Print, null, "maps")); l2.Add(Folder(dir, run, "the run itself", to, null, null, null, f => !Print(f), null, "run")); l2.RemoveAll(e => e == null); return l2;
        }
    }
}
