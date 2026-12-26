using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Verse;

namespace GoneToPlaid.Benchmark
{
    // Saves that the tests make. A test never writes over a save it didn't make and never deletes one: each file is written down with its size and time, and only a file that still looks exactly like that counts as a test's own.
    public static class TestSaves
    {
        static string List => Path.Combine(Bench.Folder, "TestSaves.txt"); static string At(string name) => GenFilePaths.FilePathForSavedGame(name);
        static Dictionary<string, string> Read() { var d = new Dictionary<string, string>(); try { if (File.Exists(List)) foreach (var l in File.ReadAllLines(List)) { var a = l.Split('\t'); if (a.Length == 2) d[a[0]] = a[1]; } } catch { } return d; }
        static void Write(Dictionary<string, string> d) { try { Directory.CreateDirectory(Path.GetDirectoryName(List)); File.WriteAllLines(List, d.Select(k => k.Key + "\t" + k.Value)); } catch (Exception e) { Log.Warning("[Gone to Plaid] The list of test saves: " + e.Message); } }
        static string Stamp(string path) { var f = new FileInfo(path); return f.Exists ? f.Length + " " + f.LastWriteTimeUtc.Ticks : ""; }
        public static bool Mine(string name) { string s = Stamp(At(name)); return s != "" && Read().TryGetValue(name, out var w) && w == s; }
        // the name a test may save under: the wished one, or with a number behind it when somebody else's save is called that
        public static string Free(string wish) { string n = wish; for (int k = 2; File.Exists(At(n)) && !Mine(n); k++) n = $"{wish} ({k})"; return n; }
        // for a save that has to have this very name: somebody else's is put aside, not written over
        public static void MakeRoom(string name) { if (!File.Exists(At(name)) || Mine(name)) return; string n = name + " (kept)"; for (int k = 2; File.Exists(At(n)); k++) n = $"{name} (kept {k})"; File.Move(At(name), At(n)); Log.Message($"[Gone to Plaid] A save with the name of the test's own was there already; it is called \"{n}\" now."); }
        public static void Wrote(string name) { string s = Stamp(At(name)); if (s == "") return; var d = Read(); d[name] = s; Write(d); }
        public static bool Delete(string name) { bool mine = Mine(name); if (mine) try { File.Delete(At(name)); } catch { return false; } else if (File.Exists(At(name))) return false; var d = Read(); if (d.Remove(name)) Write(d); return mine; }
        // what an interrupted run left behind
        public static List<string> DeleteLeft(string begin) { var r = new List<string>(); foreach (var n in Read().Keys.Where(k => k.StartsWith(begin, StringComparison.Ordinal)).ToList()) if (Delete(n)) r.Add(n); return r; }
    }
}
