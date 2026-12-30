using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Verse;

namespace GoneToPlaid
{
    // Many mods are published as they came out of their author's workshop: built for hunting bugs (a "debug build"). Such a file carries a mark that tells .NET to translate its code word by word, without making it fast: nothing is built in, everything goes through memory,
    // small sums take up to ten times as long. The mark is of use only to somebody with a debugger. In a list of 332 mods 150 of 424 code files carried it.
    // .NET notes for each code file, in one bit, whether it may make its code fast. Here that bit is set for those files, before their code is used; nothing in the files is changed, and the code does the same.
    // Where the bit is isn't written down anywhere, so it is looked for: the one place that is on in every file without the mark and off in every file with it. If there isn't exactly one such place, nothing is touched.
    public static unsafe class FastMods
    {
        const uint Allowed = 0x800; public static int files, marked, placed = -1; public static double ms; public static string why = "not looked at"; public static readonly List<string> names = new List<string>(); static bool done;
        static bool Marked(Assembly a) { try { return a.GetCustomAttribute<DebuggableAttribute>()?.IsJITOptimizerDisabled ?? false; } catch { return false; } }

        public static void Begin()
        {
            if (done) return; done = true; var t = Stopwatch.StartNew();
            try { why = Go(); } catch (Exception e) { why = "not done: " + e.Message; }
            ms = t.Elapsed.TotalMilliseconds; try { Log.Message("[Gone to Plaid] Mods published as debug builds: " + Report()); } catch { }
        }
        static string Go()
        {
            var p = Type.GetType("System.Reflection.RuntimeModule")?.GetField("m_pData", BindingFlags.Instance | BindingFlags.NonPublic); if (p == null || p.FieldType != typeof(IntPtr) || IntPtr.Size != 8) return "this .NET keeps its notes elsewhere, nothing done";
            var on = new List<IntPtr>(); var off = new List<IntPtr>(); var who = new List<string>(); var seen = new HashSet<IntPtr>();
            foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (a.IsDynamic || a.ReflectionOnly) continue; var m = a.ManifestModule; if (m == null || m.GetType().Name != "RuntimeModule") continue; var at = (IntPtr)p.GetValue(m); if (at == IntPtr.Zero || !seen.Add(at)) continue;
                files++; if (Marked(a)) { off.Add(at); who.Add(a.GetName().Name); } else on.Add(at);
            }
            if (off.Count == 0) return "none"; if (on.Count < 8) return "too few files to be sure of the place, nothing done";
            int found = 0; for (int o = 0x40; o < 0x180; o += 4)
            {
                bool ok = true; foreach (var at in on) if ((*(uint*)(at + o) & Allowed) == 0) { ok = false; break; } if (!ok) continue; foreach (var at in off) if ((*(uint*)(at + o) & Allowed) != 0) { ok = false; break; } if (!ok) continue;
                // flags are small numbers and mostly the same from file to file; an address or a count that fits by chance isn't
                if (on.Select(at => *(uint*)(at + o)).Distinct().Count() > 12 || on.Any(at => *(uint*)(at + o) > 0xFFFFFF)) continue; found++; placed = o;
            }
            if (found != 1) { placed = -1; return $"{off.Count} of {files} files, but {found} places fit instead of one: nothing done"; }
            foreach (var at in off) System.Threading.Interlocked.Or(ref *(uint*)(at + placed), Allowed); marked = off.Count; names.AddRange(who); return "";
        }
        public static string Report() => marked > 0 ? $"{marked:N0} of {files:N0} code files are, .NET may make their code fast now ({ms:0} ms)" : why;
    }
}
