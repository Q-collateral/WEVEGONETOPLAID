using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using UnityEngine;
using Verse;
using Verse.Sound;

namespace GoneToPlaid
{
    // A type by its full name. Harmony's own search goes through every type of every mod when a name isn't found at once (about 100 ms each time, more with many mods).
    public static class Named
    {
        static Assembly[] first; static readonly ConcurrentDictionary<string, Type> known = new ConcurrentDictionary<string, Type>();
        public static Type Type(string name) => known.GetOrAdd(name, n =>
        {
            first ??= new[] { typeof(Thing).Assembly, typeof(Waylith.Rendering.DrawItemFactory).Assembly, typeof(Mesh).Assembly, Assembly.GetEntryAssembly(), typeof(Named).Assembly }.Where(a => a != null).ToArray();
            foreach (var a in first) { var t = a.GetType(n, false); if (t != null) return t; }
            foreach (var a in AppDomain.CurrentDomain.GetAssemblies()) { if (a.IsDynamic) continue; var t = a.GetType(n, false); if (t != null) return t; }
            return null;
        });
        // the game's types by their short name
        public static Type Game(string name) { foreach (var s in new[] { "Verse.", "RimWorld.", "RimWorld.IO.", "Verse.AI.", "Verse.Sound.", "" }) { var t = typeof(Thing).Assembly.GetType(s + name, false); if (t != null) return t; } return AccessTools.TypeByName(name); }
    }

    // What the start of the game can do beside the main thread. Put in from the mod's constructor, before the game reads its data files, and taken out again at the main menu.
    public static class StartAhead
    {
        const string Id = "wevegone.toplaid.ahead"; static Harmony h; public static string Problem = "";
        public static void Begin()
        {
            var s = PlaidMod.Settings; if (s == null || !s.optimizationsOn) return; h = new Harmony(Id);
            if (s.speedSoundsAhead) try { SoundsAhead.Install(h); } catch (Exception e) { Problem = "sounds: " + (e.InnerException ?? e).Message; }
            if (s.speedFilesAhead) try { FilesAhead.Install(h); } catch (Exception e) { Problem += " mods' files: " + (e.InnerException ?? e).Message; }
            if (Problem != "") Log.Message("[Gone to Plaid] Left to the game while starting: " + Problem);
        }
        public static void End() { try { SoundsAhead.End(); h?.UnpatchAll(Id); } catch { } h = null; }
    }

    // ------------------------------------------------------------------------------------------------------------
    // The game opens each of its own sound files one after the other at the end of the start, on the main thread: 1.4 s of 9.1 s, half of it to find out how long each one is.
    // The engine opens mods' sounds on several threads ahead; for the game's own it doesn't. Here the engine's same function does it for them as well, as soon as the
    // game's data says which folders are used. The clip itself is still made by the main thread, in the game's order.
    public static class SoundsAhead
    {
        delegate object OpenFile(string path, bool official); static OpenFile open; static ConstructorInfo make; static MethodInfo release; static string[] extensions; static PropertyInfo ready;
        static readonly ConcurrentDictionary<string, Lazy<object>> opened = new ConcurrentDictionary<string, Lazy<object>>(); static readonly ConcurrentDictionary<string, bool> asked = new ConcurrentDictionary<string, bool>(); static bool on;
        public static int taken, waited, left, failed; public static double waitMs; static long busy;
        public static double BusyMs => busy * 1e3 / Stopwatch.Frequency;

        public static void Install(Harmony h)
        {
            var inner = typeof(AudioClip).GetNestedType("Opened", BindingFlags.NonPublic) ?? throw new Exception("no Opened"); open = (OpenFile)Delegate.CreateDelegate(typeof(OpenFile), AccessTools.Method(typeof(AudioClip), "Open", new[] { typeof(string), typeof(bool) }));
            make = AccessTools.Constructor(typeof(AudioClip), new[] { inner, typeof(string) }) ?? throw new Exception("no constructor"); release = AccessTools.Method(inner, "Release"); extensions = (string[])AccessTools.Field(typeof(Resources), "AudioClipExtensions").GetValue(null);
            ready = AccessTools.Property(Named.Type("UnityStubs.Internal.AudioBackendAccess"), "Ready") ?? throw new Exception("no Ready");
            var load = AccessTools.Method(typeof(AudioClip), "Load", new[] { typeof(string), typeof(bool) }) ?? throw new Exception("no Load"); var refs = AccessTools.Method(typeof(SubSoundDef), nameof(SubSoundDef.ResolveReferences)) ?? throw new Exception("no ResolveReferences"); on = true;
            h.Patch(load, prefix: new HarmonyMethod(typeof(SoundsAhead), nameof(Take))); h.Patch(refs, postfix: new HarmonyMethod(typeof(SoundsAhead), nameof(Ahead)));
        }
        static void Ahead(SubSoundDef __instance)
        {
            if (!on || __instance.grains == null || !(bool)ready.GetValue(null)) return;
            foreach (var g in __instance.grains) { string p = g is AudioGrain_Folder f ? f.clipFolderPath : g is AudioGrain_Clip c ? c.clipPath : null; if (string.IsNullOrEmpty(p) || !asked.TryAdd(p, true)) continue; bool folder = g is AudioGrain_Folder; ThreadPool.UnsafeQueueUserWorkItem(_ => Open("Sounds/" + p, folder), null); }
        }
        static void Open(string path, bool folder)
        {
            try
            {
                foreach (var r in folder ? Waylith.Resources.EnumerateResourcePaths(path, extensions).ToArray() : new[] { path })
                {
                    if (!on) return; var file = Waylith.Resources.FindFile(r, extensions, false); if (file == null) continue;
                    var l = new Lazy<object>(() => { long t = Stopwatch.GetTimestamp(); try { return open(file, true); } finally { Interlocked.Add(ref busy, Stopwatch.GetTimestamp() - t); } }, LazyThreadSafetyMode.ExecutionAndPublication);
                    if (opened.TryAdd(file, l)) _ = l.Value;
                }
            }
            catch { Interlocked.Increment(ref failed); }        // the main thread opens it itself then, and says what is wrong with it
        }
        static bool Take(string __0, bool __1, ref AudioClip __result)
        {
            if (!on || !__1 || __0 == null || !opened.TryRemove(__0, out var l)) return true;
            try { long t = Stopwatch.GetTimestamp(); if (!l.IsValueCreated) waited++; var o = l.Value; waitMs += (Stopwatch.GetTimestamp() - t) * 1e3 / Stopwatch.Frequency; if (o == null) return true; __result = (AudioClip)make.Invoke(new object[] { o, __0 }); taken++; return false; }
            catch { failed++; return true; }
        }
        public static void End()
        {
            on = false; foreach (var k in opened.Keys.ToArray()) if (opened.TryRemove(k, out var l)) { left++; try { if (l.IsValueCreated) release?.Invoke(l.Value, null); } catch { } }
        }
        public static string Report() => taken + left + failed == 0 ? "" : $"game's sounds opened on other threads: {taken:N0} ({BusyMs:0} ms of work), waited for {waited} of them ({waitMs:0} ms); not needed {left}, left to the game {failed}";
    }

    // ------------------------------------------------------------------------------------------------------------
    // Mods' pictures and sounds are read ahead by the engine on up to 8 threads, as long as what has been read and not used yet stays under 64 MB. On a computer with many cores
    // and enough memory the main thread is faster than that and waits. More threads and more room, by what the computer has.
    public static class FilesAhead
    {
        public static int Threads; public static long Room; static int changed;
        public static void Install(Harmony h)
        {
            int cores = Environment.ProcessorCount; long free = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes >> 20; Threads = Math.Clamp(Math.Max(cores * 5 / 8, Math.Clamp(cores / 2 - 1, 1, 8)), 1, 24); Room = Math.Clamp(free / 16, 64, 1024) << 20; if (Threads <= 8 && Room <= 64 << 20) return;
            var t = typeof(Waylith.Rendering.AssetPrefetcher); changed = 0; var p = new HarmonyMethod(typeof(FilesAhead), nameof(More));
            foreach (var n in new[] { "WorkerLoop", "Enqueue" }) h.Patch(AccessTools.Method(t, n) ?? throw new Exception("no " + n), transpiler: p); if (changed < 2) throw new Exception("its limits weren't found");
        }
        static int ThreadsNow() => Threads; static long RoomNow() => Room;
        static IEnumerable<CodeInstruction> More(IEnumerable<CodeInstruction> code)
        {
            foreach (var c in code)
            {
                if (c.opcode == OpCodes.Ldsfld && c.operand is FieldInfo f && f.Name == "MaxWorkers") { changed++; yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(FilesAhead), nameof(ThreadsNow))).MoveLabelsFrom(c); }
                else if (c.opcode == OpCodes.Ldc_I4 && c.operand is int i && i == 67108864) { changed++; yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(FilesAhead), nameof(RoomNow))).MoveLabelsFrom(c); }     // (the conversion to a long that follows changes nothing)
                else yield return c;
            }
        }
        public static string Report() => changed == 0 ? "" : $"mods' files read ahead on up to {Threads} threads (the engine: 8), up to {Room >> 20} MB at once (64)";
    }
}
