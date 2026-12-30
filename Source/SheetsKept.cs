using System; using System.Collections.Concurrent; using System.Collections.Generic; using System.Diagnostics; using System.IO; using System.Linq; using System.Reflection; using System.Runtime.CompilerServices; using System.Security.Cryptography; using System.Threading; using HarmonyLib; using Verse; using UnityEngine;

namespace GoneToPlaid
{
    // The game draws the pictures of all buildings and items onto a few very large sheets at every start, and keeps the finished sheets on the disk for the next time: a sheet's name there is made from the file, size and date
    // of every picture on it. A picture that came out of a mod's bundle, or that a mod made in code, has no file: one of them, and the whole sheet has no name and is drawn anew at each start (6 of about 10 sheets with 330 mods).
    // Here such a picture gets a stamp too: the bundle with its size and date and the picture's number in it, or a checksum of its pixels. Anything else: the game's way, drawn anew.
    public static class SheetsKept
    {
        sealed class Origin { public string bundle, file; public long number; public bool changed; }
        static readonly ConditionalWeakTable<Texture2D, Origin> from = new ConditionalWeakTable<Texture2D, Origin>(); static readonly ConcurrentDictionary<string, (long size, long date)> bundles = new ConcurrentDictionary<string, (long, long)>();
        static readonly BindingFlags A = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        static FieldInfo path, refFile, refNumber, fileName; static Func<Texture2D, object> coreOf; static Func<object, object> cpuOf, keyOf; static Func<object, byte[][]> levelsOf;
        public static int byBundle, byPixels, byKey, unknown, sheets, named, kept; public static double hashMs; static readonly List<string> strangers = new List<string>();

        internal static bool Put(Harmony h)
        {
            var stamp = AccessTools.DeclaredMethod(typeof(StaticTextureAtlas), "TryWriteSourceStamp", new[] { typeof(BinaryWriter), typeof(Texture2D) }); if (stamp == null || stamp.ReturnType != typeof(bool) || !stamp.IsStatic) throw new Exception("the game's stamp has another shape");
            var core = typeof(Texture2D).GetMethods(A).FirstOrDefault(m => m.Name == "get_CoreTexture" && m.ReturnType.FullName == "Waylith.Rendering.Texture2D"); if (core == null) throw new Exception("CoreTexture isn't there"); coreOf = Make<Texture2D>(core); var ct = core.ReturnType; cpuOf = Make(AccessTools.PropertyGetter(ct, "CpuData")); keyOf = Make(AccessTools.PropertyGetter(ct, "CacheKey")); var lv = AccessTools.PropertyGetter(AccessTools.PropertyGetter(ct, "CpuData").ReturnType, "Levels"); if (lv?.ReturnType != typeof(byte[][])) throw new Exception("the pixels have another shape"); var l = Make(lv); levelsOf = x => (byte[][])l(x);
            var reader = typeof(Texture2D).Assembly.GetType("UnityStubs.Internal.AssetBundleReader", false); var made = reader == null ? null : AccessTools.DeclaredMethod(reader, "Materialize"); if (made != null)
            {
                var r = made.GetParameters().SingleOrDefault()?.ParameterType; path = AccessTools.DeclaredField(reader, "_filePath"); refFile = r == null ? null : AccessTools.DeclaredField(r, "File"); refNumber = r == null ? null : AccessTools.DeclaredField(r, "PathId"); fileName = refFile == null ? null : AccessTools.Field(refFile.FieldType, "name");
                if (path?.FieldType != typeof(string) || refNumber?.FieldType != typeof(long)) throw new Exception("the bundles are read in another way"); h.Patch(made, postfix: new HarmonyMethod(typeof(SheetsKept), nameof(Made)));
                var apply = AccessTools.GetDeclaredMethods(typeof(Texture2D)).Where(m => m.Name == "Apply").OrderByDescending(m => m.GetParameters().Length).FirstOrDefault(); if (apply == null) throw new Exception("Apply isn't there"); h.Patch(apply, prefix: new HarmonyMethod(typeof(SheetsKept), nameof(Changed)));
            }
            h.Patch(stamp, postfix: new HarmonyMethod(typeof(SheetsKept), nameof(Stamp))); var bake = AccessTools.DeclaredMethod(typeof(StaticTextureAtlas), "Bake"); if (bake != null) h.Patch(bake, postfix: new HarmonyMethod(typeof(SheetsKept), nameof(Baked))); return true;
        }
        static Func<object, object> Make(MethodInfo getter) => Make<object>(getter ?? throw new Exception("a property isn't there"));
        static Func<T, object> Make<T>(MethodInfo getter) { var d = new System.Reflection.Emit.DynamicMethod("g", typeof(object), new[] { typeof(T) }, typeof(SheetsKept).Module, true); var il = d.GetILGenerator(); il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0); if (typeof(T) != getter.DeclaringType) il.Emit(System.Reflection.Emit.OpCodes.Castclass, getter.DeclaringType); il.Emit(System.Reflection.Emit.OpCodes.Callvirt, getter); il.Emit(System.Reflection.Emit.OpCodes.Ret); return (Func<T, object>)d.CreateDelegate(typeof(Func<T, object>)); }

        // a picture came out of a bundle
        static void Made(object __instance, object __0, object __result)
        {
            if (!(__result is Texture2D t) || from.TryGetValue(t, out _)) return; try { from.Add(t, new Origin { bundle = path.GetValue(__instance) as string, file = fileName?.GetValue(refFile.GetValue(__0)) as string ?? "", number = (long)refNumber.GetValue(__0) }); } catch (ArgumentException) { } catch (Exception e) { Trouble ??= e.Message; }
        }
        // and somebody changed its pixels afterwards: then only the pixels count
        static void Changed(Texture2D __instance) { if (__instance is not null && from.TryGetValue(__instance, out var o)) o.changed = true; }
        public static string Trouble;

        static void Stamp(BinaryWriter __0, Texture2D __1, ref bool __result)
        {
            if (__result || __1 is null || __0 == null) return; try { __result = Write(__0, __1); } catch (Exception e) { Trouble ??= e.Message; __result = false; }
        }
        public static bool Write(BinaryWriter w, Texture2D t)
        {
            var core = coreOf(t); if (core == null) return false;
            if (from.TryGetValue(t, out var o) && !o.changed && !string.IsNullOrEmpty(o.bundle))
            {
                var b = bundles.GetOrAdd(o.bundle, p => { var f = new FileInfo(p); return f.Exists ? (f.Length, f.LastWriteTimeUtc.Ticks) : (-1, 0); });
                if (b.size >= 0) { w.Write("bundle"); w.Write(o.bundle); w.Write(b.size); w.Write(b.date); w.Write(o.file); w.Write(o.number); w.Write(t.width); w.Write(t.height); byBundle++; return true; }
            }
            var cpu = cpuOf(core); var l = cpu == null ? null : levelsOf(cpu); if (l != null && l.Length > 0 && l.All(x => x != null && x.Length > 0))
            {
                long t0 = Stopwatch.GetTimestamp(); w.Write("pixels"); w.Write(t.width); w.Write(t.height); w.Write(l.Length); w.Write((int)t.format); foreach (var x in l) { w.Write(x.Length); w.Write(SHA256.HashData(x)); } hashMs += (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency; byPixels++; return true;
            }
            if (keyOf(core) is string k && k != "") { w.Write("kept"); w.Write(k); w.Write(t.width); w.Write(t.height); byKey++; return true; }
            unknown++; if (strangers.Count < 12 && !strangers.Contains(t.name)) strangers.Add(t.name); return false;
        }
        static void Baked(StaticTextureAtlas __instance) { try { sheets++; if (__instance.AdoptedFromCache) kept++; if (__instance.CacheKey(false) != null) named++; } catch (Exception e) { Trouble ??= e.Message; } }
        public static string Report() => sheets == 0 ? "" : $"{sheets} sheets, {kept} from the disk, {named} can be kept; pictures without a file: {byBundle:N0} from bundles, {byPixels:N0} by their pixels ({hashMs:0} ms), {byKey:N0} by name" + (unknown > 0 ? $", {unknown:N0} unknown (" + string.Join(", ", strangers) + ")" : "") + (Trouble != null ? "; trouble: " + Trouble : "");
        public static void Forget() { bundles.Clear(); }
    }
}
