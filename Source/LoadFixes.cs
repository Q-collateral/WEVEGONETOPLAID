using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace GoneToPlaid
{
    // ------------------------------------------------------------------------------------------------------------
    // Loading a save makes every object in it through Activator.CreateInstance(type, flags, binder, args, culture),
    // which looks up and matches the constructors again for every single object (1.1 s of a 15 s load). With no
    // constructor arguments that lookup can only pick the type's own parameterless constructor (when it has no
    // "params" constructor to compete with), so here the same constructor is called through the runtime's cached
    // default-constructor path. Same object, same constructor, same exception wrapping if it throws.
    [HarmonyPatch(typeof(ScribeExtractor), "CreateInstance")]
    public static class ScribeMakeFast
    {
        static readonly Dictionary<Type, bool> plain = new Dictionary<Type, bool>();
        public static long fast, usual;
        static bool Prepare() => PlaidMod.Settings.speedLoadFast;

        static bool Plain(Type t)
        {
            lock (plain)
            {
                if (plain.TryGetValue(t, out bool p)) return p;
                p = false;
                try
                {
                    if (t.IsClass && !t.IsAbstract && !t.ContainsGenericParameters && !t.IsCOMObject && !typeof(Delegate).IsAssignableFrom(t))
                    {
                        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;   // the game's 52
                        bool parameterless = false, competitor = false;
                        foreach (var c in t.GetConstructors(flags))
                        {
                            var ps = c.GetParameters();
                            if (ps.Length == 0) parameterless = true;
                            else if (ps[ps.Length - 1].IsDefined(typeof(ParamArrayAttribute), false) || c.CallingConvention.HasFlag(CallingConventions.VarArgs)) competitor = true;
                        }
                        p = parameterless && !competitor;
                    }
                }
                catch { p = false; }
                plain[t] = p;
                return p;
            }
        }

        [HarmonyPriority(Priority.Last)]
        static bool Prefix(Type type, object[] ctorArgs, ref IExposable __result)
        {
            if (type == null || (ctorArgs != null && ctorArgs.Length != 0) || !Plain(type)) { usual++; return true; }
            __result = (IExposable)Activator.CreateInstance(type, nonPublic: true);
            fast++;
            return false;
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // Every thing in a save has its ID number read from its ID text with a regular expression ("\d+$"), 0.4 s for a
    // large colony. Here the trailing digits are read directly when they are plain 0-9 and short enough to be a
    // number; anything else (other digit characters, a trailing line break, no digits, very long numbers, null) goes
    // to the game's own code, with its own error message.
    [HarmonyPatch(typeof(Thing), nameof(Thing.IDNumberFromThingID))]
    public static class ThingIdFast
    {
        public static long fast, usual;
        static bool Prepare() => PlaidMod.Settings.speedLoadFast;

        internal static bool TryRead(string s, out int value)
        {
            value = 0;
            if (s == null) return false;
            int end = s.Length;
            if (end == 0) return false;
            char last = s[end - 1];
            if (last < '0' || last > '9') return false;
            int start = end - 1;
            while (start > 0 && s[start - 1] >= '0' && s[start - 1] <= '9') start--;
            if (start > 0 && char.IsDigit(s[start - 1])) return false;   // a non-ASCII digit would be part of the match
            if (end - start > 9) return false;                           // could be past int.MaxValue
            int v = 0;
            for (int i = start; i < end; i++) v = v * 10 + (s[i] - '0');
            value = v;
            return true;
        }

        [HarmonyPriority(Priority.Last)]
        static bool Prefix(string thingID, ref int __result)
        {
            if (!TryRead(thingID, out int v)) { usual++; return true; }
            __result = v; fast++;
            return false;
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // Snow, sand, fog and darkness each build the same grid for every 17x17 map section: 9 corners per cell and 8
    // triangles, added one at a time (about 10,000 list adds per section, 3,500 sections on a 1000x1000 map, at
    // every load and every new map; snow again whenever it changes). Here the same numbers are written straight into
    // the lists, in the same order, and the lists end up the same (same counts, same capacity).
    [HarmonyPatch(typeof(SectionLayerGeometryMaker_Solid), nameof(SectionLayerGeometryMaker_Solid.MakeBaseGeometry))]
    public static class BaseGeometryFast
    {
        public static long sections;
        static bool Prepare() => PlaidMod.Settings.speedLoadFast;

        // the game's two loops, written straight into the lists (internal for the tests)
        internal static void Fill(List<Vector3> verts, List<int> tris, CellRect rect, float y)
        {
            int area = rect.Area;

            verts.Capacity = area * 9;
            int nv = 0;
            if (rect.maxX >= rect.minX && rect.maxZ >= rect.minZ) nv = (rect.maxX - rect.minX + 1) * (rect.maxZ - rect.minZ + 1) * 9;
            CollectionsMarshal.SetCount(verts, nv);
            var v = CollectionsMarshal.AsSpan(verts);
            int k = 0;
            for (int x = rect.minX; x <= rect.maxX; x++)
                for (int z = rect.minZ; z <= rect.maxZ; z++)
                {
                    v[k++] = new Vector3(x, y, z);
                    v[k++] = new Vector3(x, y, z + 0.5f);
                    v[k++] = new Vector3(x, y, z + 1);
                    v[k++] = new Vector3(x + 0.5f, y, z + 1);
                    v[k++] = new Vector3(x + 1, y, z + 1);
                    v[k++] = new Vector3(x + 1, y, z + 0.5f);
                    v[k++] = new Vector3(x + 1, y, z);
                    v[k++] = new Vector3(x + 0.5f, y, z);
                    v[k++] = new Vector3(x + 0.5f, y, z + 0.5f);
                }

            int count = area * 8 * 3;
            tris.Capacity = count;
            // the game adds 24 at a time while the list is shorter than count, so it can end past count
            int groups = count <= 0 ? 0 : (count + 23) / 24;
            CollectionsMarshal.SetCount(tris, groups * 24);
            var t = CollectionsMarshal.AsSpan(tris);
            int j = 0;
            for (int g = 0, i = 0; g < groups; g++, i += 9)
            {
                t[j++] = i + 7; t[j++] = i; t[j++] = i + 1;
                t[j++] = i + 1; t[j++] = i + 2; t[j++] = i + 3;
                t[j++] = i + 3; t[j++] = i + 4; t[j++] = i + 5;
                t[j++] = i + 5; t[j++] = i + 6; t[j++] = i + 7;
                t[j++] = i + 7; t[j++] = i + 1; t[j++] = i + 8;
                t[j++] = i + 1; t[j++] = i + 3; t[j++] = i + 8;
                t[j++] = i + 3; t[j++] = i + 5; t[j++] = i + 8;
                t[j++] = i + 5; t[j++] = i + 7; t[j++] = i + 8;
            }
        }

        [HarmonyPriority(Priority.Last)]
        static bool Prefix(Section section, LayerSubMesh sm, AltitudeLayer altitudeLayer)
        {
            sm.Clear((MeshParts)3);
            var rect = new CellRect(section.botLeft.x, section.botLeft.z, 17, 17);
            rect.ClipInsideMap(section.map);
            float y = Altitudes.AltitudeFor(altitudeLayer);
            Fill(sm.verts, sm.tris, rect, y);
            sm.FinalizeMesh((MeshParts)3);
            sections++;
            return false;
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // Spawning a thing first copies the thing list of every cell it covers and checks each thing there for being
    // wiped by the new one (every thing spawned while loading a save or making a map). Here the cells are checked
    // first without copying anything; only when something there would be wiped does the game's own code run, from
    // the start. When nothing would be wiped the game's code does nothing at all, so skipping it changes nothing.
    [HarmonyPatch(typeof(GenSpawn), nameof(GenSpawn.WipeAndRefundExistingThings))]
    public static class WipeCheckFirst
    {
        public static long skipped, ran;
        static bool Prepare() => PlaidMod.Settings.speedLoadFast;

        [HarmonyPriority(Priority.Last)]
        static bool Prefix(IntVec3 thingPos, Rot4 thingRot, BuildableDef thingDef, Map map)
        {
            if (thingDef == null || map == null) return true;
            var rect = GenAdj.OccupiedRect(thingPos, thingRot, thingDef.Size);
            var grid = map.thingGrid;
            for (int z = rect.minZ; z <= rect.maxZ; z++)
                for (int x = rect.minX; x <= rect.maxX; x++)
                {
                    var c = new IntVec3(x, 0, z);
                    if (!c.InBounds(map)) { ran++; return true; }   // the game's own code decides what happens there
                    var list = grid.ThingsListAt(c);
                    for (int i = 0; i < list.Count; i++)
                        if (GenSpawn.SpawningWipes(thingDef, list[i].def, false)) { ran++; return true; }
                }
            skipped++;
            return false;
        }
    }
}
