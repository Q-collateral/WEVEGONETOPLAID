using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using HarmonyLib;
using Verse;

namespace GoneToPlaid.Benchmark
{
    // Where the process's memory is while a map is loaded: what the OS has handed out (by kind and by block size), what
    // the garbage collector holds (used, gaps, held but empty, by generation), the engine's own native allocations and
    // the engine's graphics memory report. Asked for at the end of a map size run, paused; nothing is changed.
    public static class MemoryMap
    {
        [StructLayout(LayoutKind.Sequential)]
        struct Info { public IntPtr BaseAddress, AllocationBase; public uint AllocationProtect, Partition; public UIntPtr RegionSize; public uint State, Protect, Type, Pad; }
        [DllImport("kernel32.dll")] static extern UIntPtr VirtualQuery(IntPtr address, out Info info, UIntPtr length);
        static string Mb(double bytes) => (bytes / 1048576).ToString("N0") + " MB";

        public static string Take()
        {
            var sb = new StringBuilder();
            try { Gc(sb); } catch (Exception e) { sb.AppendLine("      garbage collector: failed, " + e.Message); }
            try { Native(sb); } catch (Exception e) { sb.AppendLine("      engine native memory: failed, " + (e.InnerException ?? e).Message); }
            try { Os(sb); } catch (Exception e) { sb.AppendLine("      from the OS: failed, " + e.Message); }
            try { Gpu(sb); } catch (Exception e) { sb.AppendLine("      graphics memory: failed, " + (e.InnerException ?? e).Message); }
            return sb.ToString();
        }

        static void Gc(StringBuilder sb)
        {
            var i = GC.GetGCMemoryInfo(GCKind.Any);
            sb.AppendLine($"      garbage collector: {Mb(i.TotalCommittedBytes)} held from the OS, heap {Mb(i.HeapSizeBytes)} with {Mb(i.FragmentedBytes)} of gaps, so {Mb(i.TotalCommittedBytes - i.HeapSizeBytes)} held but empty; pinned objects {i.PinnedObjectsCount:N0}");
            var names = new[] { "gen 0", "gen 1", "gen 2", "large objects", "pinned" };
            var g = i.GenerationInfo; var parts = new List<string>();
            for (int k = 0; k < g.Length && k < names.Length; k++) parts.Add($"{names[k]} {Mb(g[k].SizeAfterBytes)} ({Mb(g[k].FragmentationAfterBytes)} gaps)");
            sb.AppendLine("        " + string.Join(", ", parts));
        }

        static void Native(StringBuilder sb)
        {
            var t = Named.Type("Waylith.Runtime.NativeAllocationRuntime");
            var s = t?.GetMethod("GetDiagnosticsSnapshot", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)?.Invoke(null, null);
            if (s == null) { sb.AppendLine("      engine native memory: no report in this engine"); return; }
            object P(object o, string n) => o.GetType().GetProperty(n, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(o);
            sb.AppendLine($"      engine native memory (native arrays and lists): {Mb(Convert.ToDouble(P(s, "TotalBytes")))} in {Convert.ToInt64(P(s, "TotalCount")):N0} blocks");
            if (P(s, "Buckets") is IEnumerable bs)
            {
                var rows = new List<(double size, string text)>();
                foreach (var b in bs)
                {
                    double size = 0; var bits = new List<string>();
                    foreach (var p in b.GetType().GetProperties()) { object v; try { v = p.GetValue(b); } catch { continue; } if (p.Name.Contains("Bytes")) size = Math.Max(size, Convert.ToDouble(v)); bits.Add(p.Name + " " + v); }
                    foreach (var f in b.GetType().GetFields()) { var v = f.GetValue(b); if (f.Name.Contains("Bytes")) size = Math.Max(size, Convert.ToDouble(v)); bits.Add(f.Name + " " + v); }
                    rows.Add((size, string.Join(", ", bits)));
                }
                foreach (var r in rows.OrderByDescending(r => r.size).Take(8)) sb.AppendLine("        " + r.text);
            }
        }

        static void Os(StringBuilder sb)
        {
            if (!OperatingSystem.IsWindows()) { sb.AppendLine("      from the OS: only on Windows"); return; }
            double priv = 0, image = 0, mapped = 0, reserved = 0, combined = 0; long regions = 0;
            var by = new Dictionary<int, (long n, double bytes)>();
            var alloc = new Dictionary<IntPtr, double>();
            ulong a = 0; var len = (UIntPtr)Marshal.SizeOf<Info>();
            while (a < 0x7FFFFFFF0000UL && VirtualQuery((IntPtr)(long)a, out var m, len) != UIntPtr.Zero)
            {
                ulong size = (ulong)m.RegionSize; if (size == 0) break;
                if (m.State == 0x1000)
                {
                    regions++;
                    if (m.Type == 0x20000)
                    {
                        priv += size; if ((m.Protect & 0x400) != 0) combined += size;
                        alloc.TryGetValue(m.AllocationBase, out var was); alloc[m.AllocationBase] = was + size;
                    }
                    else if (m.Type == 0x1000000) image += size; else mapped += size;
                }
                else if (m.State == 0x2000) reserved += size;
                a = (ulong)(long)m.BaseAddress + size;
            }
            foreach (var kv in alloc) { int k = kv.Value >= 1 << 30 ? 5 : kv.Value >= 256 << 20 ? 4 : kv.Value >= 64 << 20 ? 3 : kv.Value >= 16 << 20 ? 2 : kv.Value >= 1 << 20 ? 1 : 0; by.TryGetValue(k, out var x); by[k] = (x.n + 1, x.bytes + kv.Value); }
            var names = new[] { "under 1 MB", "1-16 MB", "16-64 MB", "64-256 MB", "256 MB-1 GB", "over 1 GB" };
            sb.AppendLine($"      from the OS: {Mb(priv)} private, {Mb(image)} program files, {Mb(mapped)} mapped (shared with the graphics driver or files), {Mb(reserved)} only reserved; {Mb(combined)} of the private part is write-combined (upload memory for the graphics card); {regions:N0} regions");
            sb.AppendLine("        private, by the size of each block: " + string.Join(", ", by.OrderByDescending(k => k.Key).Select(k => $"{names[k.Key]} {k.Value.n:N0} blocks {Mb(k.Value.bytes)}")));
            sb.AppendLine("        largest private blocks: " + string.Join(", ", alloc.Values.OrderByDescending(v => v).Take(12).Select(v => Mb(v))));
        }

        static void Gpu(StringBuilder sb)
        {
            var t = Named.Type("Waylith.Graphics.GpuMemoryReport");
            var m = t?.GetMethod("BuildReport", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            if (m == null) { sb.AppendLine("      graphics memory: no report in this engine"); return; }
            var text = (string)m.Invoke(null, new object[] { false }) ?? "";
            var lines = text.Replace("\r", "").Split('\n').Where(l => l.Trim().Length > 0).Take(90).ToList();
            sb.AppendLine("      graphics memory, the engine's own report:");
            foreach (var l in lines) sb.AppendLine("        " + (l.Length > 220 ? l.Substring(0, 220) : l));
        }

        // every object on the heap, with the map loaded (the game stands still while the runtime walks it)
        public static string Heap(string label, int seconds)
        {
            if (Recorder.Recording) Recorder.Stop();
            if (!Recorder.Start(label, heap: true)) return "the recorder couldn't start: " + Recorder.LastError;
            Thread.Sleep(seconds * 1000);
            var f = Recorder.Stop();
            return f == null ? "(none)" : Path.GetFileName(f);
        }
    }
}
