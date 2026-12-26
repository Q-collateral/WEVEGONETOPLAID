using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Verse;

namespace GoneToPlaid
{
    // The map's list of everything that is on it. When a thing goes, the game moves everything behind it up by one place: 28 million on a map of 7000 x 7000. Until now the gaps were left and closed together, 129 ms each time. Now the last thing of the list
    // moves into the gap: one move and nothing to close. (The game does the same in its lists by kind. Nothing asks for the order of this one: saving, ticking and searching all go by the other lists.)
    // For that the place of each thing has to be known: 4 bytes for each, 0.1 GB at 7000 x 7000. What is added at the end is written down when the next thing goes.
    public static class OneMove
    {
        sealed class State { public IntPosMap pos; public int known, version, strikes; public bool ok, never; }
        static readonly ConditionalWeakTable<List<Thing>, State> of = new ConditionalWeakTable<List<Thing>, State>(); static readonly AccessTools.FieldRef<List<Thing>, int> versionOf = AccessTools.FieldRefAccess<List<Thing>, int>("_version");
        public static int From = 1 << 17; public static bool Off; public static long moved, written, followed, missed; static string why = "";
        public static void Zero() => moved = written = followed = missed = 0; public static string Report() => moved == 0 ? "" : $"the map's list of things: {moved:N0} taken out with one move each, {followed:N0} new ones followed, written down {written:N0} times{(missed > 0 ? $", {missed:N0} left to the old way" : "")}{(why == "" ? "" : " (" + why + ")")}";
        public static void Prepare(Map m) { if (Off || !(m?.spawnedThings is ThingOwner<Thing> all) || !LaterRemovals.Ready) return; var l = LaterRemovals.Inner(all); if (l.Count >= From) Write(l, of.GetValue(l, _ => new State())); }
        static bool Write(List<Thing> l, State s)
        {
            s.ok = false; if (s.never) return false; if (!ListIndex.Fill(l, ref s.pos))
            {
                int highest = 0; for (int i = 0; i < l.Count; i++) if (l[i] == null) return Never(s, "a place without a thing"); else highest = Math.Max(highest, l[i].thingIDNumber); if (s.pos == null || s.pos.Capacity < l.Count) s.pos = new IntPosMap(l.Count + l.Count / 4, highest); else s.pos.Clear();
                for (int i = 0; i < l.Count; i++) if (!s.pos.TryAdd(l[i].thingIDNumber, i)) return Never(s, "a number is there twice: " + l[i]);
            }
            s.known = l.Count; s.version = versionOf(l); s.ok = true; written++; return true;
        }
        static bool Never(State s, string what) { s.never = true; s.pos = null; why = what; return false; }
        // false: nothing was done
        public static bool Take(List<Thing> l, Thing t)
        {
            if (Off || l.Count < From) return false; var s = of.GetValue(l, _ => new State()); if (s.never) { missed++; return false; }
            // only added to since the last time? (each addition counts the list's own number up by one)
            if (!s.ok || l.Count < s.known || versionOf(l) - s.version != l.Count - s.known) { if (s.ok && ++s.strikes > 50) { Never(s, "changed by others all the time"); return false; } if (!Write(l, s)) return false; }
            for (int i = s.known; i < l.Count; i++) { var x = l[i]; if (x == null || !s.pos.TryAdd(x.thingIDNumber, i)) { s.ok = false; if (!Write(l, s)) return false; break; } followed++; } s.known = l.Count; s.version = versionOf(l);
            if (!s.pos.TryGet(t.thingIDNumber, out int at) || at >= l.Count || !ReferenceEquals(l[at], t)) { missed++; s.ok = false; return false; }
            int end = l.Count - 1; var last = l[end]; l[at] = last; l.RemoveAt(end); s.pos.Remove(t.thingIDNumber); if (at != end) s.pos.Set(last.thingIDNumber, at); s.known = l.Count; s.version = versionOf(l); moved++; return true;
        }
    }
}
