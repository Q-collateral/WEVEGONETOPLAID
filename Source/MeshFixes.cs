using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace GoneToPlaid
{
    // ------------------------------------------------------------------------------------------------------------
    // Map section meshes: every time a section of the map is redrawn (whenever a thing in it appears, moves or
    // goes), its texture coordinates are handed to the engine as a list of 2- or 3-number points, which the engine
    // turns into 4-number points one at a time, asking the list for each point once per number (3.5% of loading a
    // save, 1.5% of a 350-a-side fight). The same points are written into the same new array here in one pass over
    // the list's own storage, then handed to the engine exactly as it does it. Only used while the engine's method is
    // the one this was written against; otherwise the engine's own runs.
    public static class MeshUvsFast
    {
        static readonly MethodInfo ensure = AccessTools.Method(typeof(Mesh), "EnsureCompatCacheLoaded");
        static readonly MethodInfo setCompat = AccessTools.Method(typeof(Mesh), "SetCompatUv");
        static readonly MethodInfo rebuild = AccessTools.Method(typeof(Mesh), "RebuildFromCompat");
        static readonly Action<Mesh> Ensure = ensure == null ? null : AccessTools.MethodDelegate<Action<Mesh>>(ensure);
        static readonly Action<Mesh, int, Vector4[]> SetCompat = setCompat == null ? null : AccessTools.MethodDelegate<Action<Mesh, int, Vector4[]>>(setCompat);
        static readonly Action<Mesh> Rebuild = rebuild == null ? null : AccessTools.MethodDelegate<Action<Mesh>>(rebuild);
        public static long calls2, calls3, points; public static string notUsed;

        // the engine's method: ThrowIfNull, EnsureCompatCacheLoaded, new Vector4[Count], each point (x, y[, z], 0...),
        // SetCompatUv(channel, array), RebuildFromCompat
        internal static bool Shape(MethodBase m, int numbers)
        {
            try
            {
                if (Ensure == null || SetCompat == null || Rebuild == null) { notUsed = "the engine's helper methods are not there"; return false; }
                var il = PatchProcessor.GetOriginalInstructions(m);
                var calls = il.Where(c => c.opcode == OpCodes.Call || c.opcode == OpCodes.Callvirt).Select(c => (c.operand as MethodBase)?.Name).ToList();
                var want = new List<string> { "ThrowIfNull", "EnsureCompatCacheLoaded", "get_Count" };
                for (int i = 0; i < numbers; i++) want.Add("get_Item");
                want.AddRange(new[] { "get_Count", "SetCompatUv", "RebuildFromCompat" });
                var news = il.Where(c => c.opcode == OpCodes.Newarr).Select(c => c.operand as Type).ToList();
                var ctors = il.Where(c => c.opcode == OpCodes.Newobj).Select(c => (c.operand as ConstructorInfo)?.DeclaringType).ToList();
                var zeros = il.Count(c => c.opcode == OpCodes.Ldc_R4 && c.operand is float f && f == 0f);
                bool ok = calls.SequenceEqual(want) && news.Count == 1 && news[0] == typeof(Vector4) && ctors.Count == 1 && ctors[0] == typeof(Vector4) && zeros == 4 - numbers;
                if (!ok) notUsed = "the engine's texture-coordinate method is not the one this was written for";
                return ok;
            }
            catch (Exception e) { notUsed = "could not read the engine's method: " + e.Message; return false; }
        }

        [HarmonyPatch(typeof(Mesh), nameof(Mesh.SetUVs), new[] { typeof(int), typeof(List<Vector3>) })]
        static class Patch3
        {
            static bool Prepare(MethodBase original) => PlaidMod.Settings.speedMeshArrays && (original == null || Shape(original, 3));
            static bool Prefix(Mesh __instance, int channel, List<Vector3> uvs)
            {
                if (uvs == null) return true;
                Ensure(__instance);
                var s = CollectionsMarshal.AsSpan(uvs);
                var a = new Vector4[s.Length];
                for (int i = 0; i < s.Length; i++) { ref readonly var p = ref s[i]; a[i] = new Vector4(p.x, p.y, p.z, 0f); }
                SetCompat(__instance, channel, a);
                Rebuild(__instance);
                calls3++; points += a.Length;
                return false;
            }
        }

        [HarmonyPatch(typeof(Mesh), nameof(Mesh.SetUVs), new[] { typeof(int), typeof(List<Vector2>) })]
        static class Patch2
        {
            static bool Prepare(MethodBase original) => PlaidMod.Settings.speedMeshArrays && (original == null || Shape(original, 2));
            static bool Prefix(Mesh __instance, int channel, List<Vector2> uvs)
            {
                if (uvs == null) return true;
                Ensure(__instance);
                var s = CollectionsMarshal.AsSpan(uvs);
                var a = new Vector4[s.Length];
                for (int i = 0; i < s.Length; i++) { ref readonly var p = ref s[i]; a[i] = new Vector4(p.x, p.y, 0f, 0f); }
                SetCompat(__instance, channel, a);
                Rebuild(__instance);
                calls2++; points += a.Length;
                return false;
            }
        }

        public static string Describe() => notUsed != null ? "section texture coordinates: the engine's way (" + notUsed + ")"
            : $"section texture coordinates handed over in one pass {calls3 + calls2:N0} times ({points:N0} points)";
    }
}
