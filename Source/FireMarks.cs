using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using Verse;

namespace GoneToPlaid
{
    // Is this thing, this person or this tile burning? The game asks that all over the map as a safety check (lying in bed, talking, eating, what to
    // do next), also when nothing burns anywhere, and each time it goes through what is attached to the person or lies on the tile. Fires start and end
    // one at a time, so that is when it is written down: one bit for each tile and a number of tiles for the map; and a set of those who have a
    // fire on them. How big a fire is and where it goes next stay with the game's own fires, nothing about them is kept here.
    public static class FireMarks
    {
        sealed class Tiles { public Map map; public int width, height, n; public ulong[] bits; }
        static readonly List<Tiles> all = new List<Tiles>(); static Tiles last;
        static HashSet<Thing> burning = new HashSet<Thing>(ReferenceEqualityComparer.Instance); static bool known;     // (known: every fire put on somebody in this game was heard)
        // one bit for the last part of a person's number, so almost everybody who doesn't burn is answered without looking into the set
        static readonly ulong[] maybe = new ulong[16]; static void Marks() { Array.Clear(maybe); foreach (var t in burning) { int k = t.thingIDNumber & 1023; maybe[k >> 6] |= 1UL << (k & 63); } }
        static ThingDef[] fires; static int firesFor = -1;
        [ThreadStatic] static bool inside;
        public static bool Check; public static long tiles, people, none, compared, wrong, begun, ended; static string first = "";
        public static void Zero() { tiles = people = none = compared = wrong = begun = ended = 0; first = ""; }
        public static string Report(long ticks) { double t = Math.Max(1, ticks); return $"is it burning: asked about tiles {tiles / t:0.0} a tick, about people {people / t:0.0}, {100.0 * none / Math.Max(1, tiles + people):0}% answered by nothing burning at all; fires begun {begun:N0}, ended {ended:N0}" + (compared > 0 ? $"; compared {compared:N0}, different {wrong:N0} {first}" : ""); }
        public static void Forget() { lock (all) { all.Clear(); last = null; } }

        static Tiles Of(Map m)
        {
            var s = last; if (s != null && ReferenceEquals(s.map, m)) return s;
            lock (all)
            {
                for (int i = 0; i < all.Count; i++) if (ReferenceEquals(all[i].map, m)) return last = all[i];
                if (m.listerThings == null || m.thingGrid == null) return null; int defs = DefDatabase<ThingDef>.DefCount; if (firesFor != defs) { fires = DefDatabase<ThingDef>.AllDefsListForReading.Where(d => d.thingClass != null && typeof(Fire).IsAssignableFrom(d.thingClass)).ToArray(); firesFor = defs; }
                s = new Tiles { map = m, width = m.Size.x, height = m.Size.z, bits = new ulong[(m.Size.x * m.Size.z >> 6) + 1] };
                foreach (var d in fires) { var l = m.listerThings.ThingsOfDef(d); for (int i = 0; i < l.Count; i++) if (l[i] is Fire f && f.parent == null) foreach (var c in f.OccupiedRect()) Put(s, c, true); }
                all.Add(s); return last = s;
            }
        }
        static void Put(Tiles s, IntVec3 c, bool on) { if ((uint)c.x >= (uint)s.width || (uint)c.z >= (uint)s.height) return; int i = c.z * s.width + c.x; ref ulong w = ref s.bits[i >> 6]; ulong b = 1UL << (i & 63); if (((w & b) != 0) == on) return; w ^= b; s.n += on ? 1 : -1; }
        static bool Burns(Tiles s, IntVec3 c) { int i = c.z * s.width + c.x; return (s.bits[i >> 6] >> (i & 63) & 1) != 0; }
        static bool Has(Tiles s, IntVec3 c) => (uint)c.x < (uint)s.width && (uint)c.z < (uint)s.height;
        // a fire began or ended on this tile: what lies there now?
        static void Again(Map m, IntVec3 c) { Tiles s = null; lock (all) for (int i = 0; i < all.Count; i++) if (ReferenceEquals(all[i].map, m)) s = all[i]; if (s == null || !Has(s, c)) return; bool on = false; var l = m.thingGrid.ThingsListAtFast(c); for (int i = 0; i < l.Count && !on; i++) on = l[i] is Fire f && f.parent == null; Put(s, c, on); }

        // the answer, if it is known; false: ask the game
        internal static bool Tile(IntVec3 c, Map m, out bool yes)
        {
            yes = false; if (inside || !MapWork.Has(MapWork.Fires)) return false; var s = Of(m); if (s == null || !Has(s, c)) return false; tiles++; if (s.n == 0) none++; else yes = Burns(s, c); if (Check) Same(c, m, ref yes); return true;
        }
        static bool Thing(Thing t, out bool yes)
        {
            yes = false; if (inside || t == null || !MapWork.Has(MapWork.Fires)) return false;
            if (t is Pawn && t.def.size.x == 1 && t.def.size.z == 1)
            {
                if (!known) return false; people++; if (burning.Count == 0) none++; else { int k = t.thingIDNumber & 1023; yes = (maybe[k >> 6] >> (k & 63) & 1) != 0 && !t.Destroyed && t.Spawned && burning.Contains(t); }
                if (Check) Same(t, ref yes); return true;
            }
            if (t.Destroyed || !t.Spawned) return true;
            var s = Of(t.Map); if (s == null) return false; tiles++; if (s.n == 0) none++; else if (t.def.size.x == 1 && t.def.size.z == 1) { if (!Has(s, t.Position)) return false; yes = Burns(s, t.Position); } else foreach (var c in t.OccupiedRect()) { if (!Has(s, c)) return false; if (Burns(s, c)) { yes = true; break; } }
            if (Check) Same(t, ref yes); return true;
        }
        static void Same(IntVec3 c, Map m, ref bool yes) { bool g; inside = true; try { g = FireUtility.ContainsStaticFire(c, m); } finally { inside = false; } compared++; if (g != yes) { Wrong($"tile {c}: {yes}, the game {g}"); yes = g; } }
        static void Same(Thing t, ref bool yes) { bool g; inside = true; try { g = t.IsBurning(); } finally { inside = false; } compared++; if (g != yes) { Wrong($"{t}: {yes}, the game {g}"); yes = g; } }
        static void Wrong(string s) { if (wrong++ == 0) { first = s; Log.Warning("[Gone to Plaid] Whether something burns differs from the game's answer: " + s); } }

        [HarmonyPatch(typeof(FireUtility), nameof(FireUtility.IsBurning), typeof(Thing))]
        static class Patch_Asked { [HarmonyPriority(Priority.Last)] static bool Prefix(Thing __0, ref bool __result, bool __runOriginal) { if (!__runOriginal || !Thing(__0, out bool yes)) return true; __result = yes; return false; } }
        [HarmonyPatch(typeof(FireUtility), nameof(FireUtility.ContainsStaticFire))]
        static class Patch_Tile { [HarmonyPriority(Priority.Last + 1)] static bool Prefix(IntVec3 __0, Map __1, ref bool __result, bool __runOriginal) { if (!__runOriginal || __1 == null || !Tile(__0, __1, out bool yes)) return true; __result = yes; return false; } }

        [HarmonyPatch(typeof(Fire), nameof(Fire.SpawnSetup))]
        static class Patch_Begun { static void Postfix(Fire __instance) { begun++; if (!__instance.Spawned) return; var m = __instance.Map; if (__instance.parent == null) foreach (var c in __instance.OccupiedRect()) Again(m, c); } }
        [HarmonyPatch(typeof(Fire), nameof(Fire.DeSpawn))]
        static class Patch_Ended { static void Prefix(Fire __instance, out (Map m, CellRect r) __state) => __state = __instance.Spawned ? (__instance.Map, __instance.OccupiedRect()) : default; static void Postfix((Map m, CellRect r) __state) { if (__state.m == null) return; ended++; foreach (var c in __state.r) Again(__state.m, c); } }
        [HarmonyPatch(typeof(CompAttachBase), nameof(CompAttachBase.AddAttachment))]
        static class Patch_On { static void Postfix(CompAttachBase __instance, AttachableThing __0) { if (__0 is Fire f) { if (f.def == ThingDefOf.Fire) { burning.Add(__instance.parent); Marks(); } if (f.Spawned) foreach (var c in f.OccupiedRect()) Again(f.Map, c); } } }
        [HarmonyPatch(typeof(CompAttachBase), nameof(CompAttachBase.RemoveAttachment))]
        static class Patch_Off { static void Postfix(CompAttachBase __instance) { if (burning.Count > 0 && __instance.GetAttachment(ThingDefOf.Fire) == null) { burning.Remove(__instance.parent); Marks(); } } }
        // everybody who burns in this game was put into this set after this
        [HarmonyPatch(typeof(Game), MethodType.Constructor, new Type[0])]
        static class Patch_Game { static void Prefix() { burning = new HashSet<Thing>(ReferenceEqualityComparer.Instance); known = true; Marks(); Forget(); } }
        // the game has ended: nobody of it is kept (known stays: the next game starts with an empty list)
        public static void Empty() { burning = new HashSet<Thing>(ReferenceEqualityComparer.Instance); Marks(); Forget(); }
        public static void Stop() { known = false; burning = new HashSet<Thing>(ReferenceEqualityComparer.Instance); Marks(); Forget(); }
    }
}
