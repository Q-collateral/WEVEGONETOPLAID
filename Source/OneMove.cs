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
        // odd: where the things are that have no number (dust, sparks and other effects) or one that another thing has too
        sealed class State { public IntPosMap pos; public HashSet<int> twice; public readonly Dictionary<Thing, int> odd = new Dictionary<Thing, int>(ReferenceEqualityComparer.Instance); public int known, version, strikes; public bool ok, never; public bool Odd(int id) => id < 0 || twice != null && twice.Contains(id); }
        static readonly ConditionalWeakTable<List<Thing>, State> of = new ConditionalWeakTable<List<Thing>, State>(); static readonly AccessTools.FieldRef<List<Thing>, int> versionOf = AccessTools.FieldRefAccess<List<Thing>, int>("_version");
        public static int From = 1 << 17; public static bool Off; public static long moved, written, followed, missed; static string why = "";
        public static void Zero() => moved = written = followed = missed = 0; public static string Report() => moved == 0 ? "" : $"the map's list of things: {moved:N0} taken out with one move each, {followed:N0} new ones followed, written down {written:N0} times{(missed > 0 ? $", {missed:N0} left to the old way" : "")}{(why == "" ? "" : " (" + why + ")")}";
        public static void Prepare(Map m) { if (Off || !(m?.spawnedThings is ThingOwner<Thing> all) || !LaterRemovals.Ready) return; var l = LaterRemovals.Inner(all); if (l.Count >= From) Write(l, of.GetValue(l, _ => new State())); }
        const int Most = 1 << 21;
        static bool Write(List<Thing> l, State s)
        {
            s.ok = false; s.twice = null; s.odd.Clear(); if (s.never) return false; if (!ListIndex.Fill(l, ref s.pos))
            {
                int highest = 0; for (int i = 0; i < l.Count; i++) if (l[i] == null) return Never(s, "a place without a thing"); else highest = Math.Max(highest, l[i].thingIDNumber); if (s.pos == null || s.pos.Capacity < l.Count || s.pos.Direct && !s.pos.Fits(highest)) s.pos = new IntPosMap(l.Count + l.Count / 4, highest); else s.pos.Clear();
                for (int i = 0; i < l.Count; i++) if (!Add(l, s, l[i], i)) return false;
            }
            s.known = l.Count; s.version = versionOf(l); s.ok = true; written++; if (s.twice != null && !said) { said = true; Log.Message($"[Gone to Plaid] {s.twice.Count:N0} numbers are used by more than one of the map's {l.Count:N0} things, the first is {l.Find(t => s.twice.Contains(t.thingIDNumber))}. Nothing is wrong with that here."); } return true;
        } static bool said;
        // where one more thing is. The second one with the same number takes the first one with it to the odd ones
        static bool Add(List<Thing> l, State s, Thing t, int i)
        {
            if (t == null) return Never(s, "a place without a thing"); int id = t.thingIDNumber; if (!s.Odd(id)) { if (s.pos.TryAdd(id, i)) return true; if (s.pos.TryGet(id, out int j)) { if ((uint)j >= (uint)l.Count || l[j] == null || l[j].thingIDNumber != id || ReferenceEquals(l[j], t)) return Never(s, "the same thing is there twice: " + t); (s.twice ??= new HashSet<int>()).Add(id); s.odd[l[j]] = j; s.pos.Remove(id); } else return Never(s, "a number that can't be written down: " + t); }
            if (!s.odd.TryAdd(t, i)) return Never(s, "the same thing is there twice: " + t); return s.odd.Count <= Most || Never(s, "many things without a number of their own: " + t);
        }
        static bool Never(State s, string what) { s.never = true; s.pos = null; why = what; Log.Message("[Gone to Plaid] The map's list of things is kept the slower way: " + what + "."); return false; }
        // false: nothing was done
        public static bool Take(List<Thing> l, Thing t)
        {
            if (Off || l.Count < From) return false; var s = of.GetValue(l, _ => new State()); if (s.never) { missed++; return false; }
            // only added to since the last time? (each addition counts the list's own number up by one)
            if (!s.ok || l.Count < s.known || versionOf(l) - s.version != l.Count - s.known) { if (s.ok && ++s.strikes > 50) { Never(s, "changed by others all the time"); return false; } if (!Write(l, s)) return false; }
            for (int i = s.known; i < l.Count; i++) { if (!Add(l, s, l[i], i)) return false; followed++; } s.known = l.Count; s.version = versionOf(l);
            int id = t.thingIDNumber, at; bool odd = s.Odd(id); if (odd) { if (!s.odd.TryGetValue(t, out at)) at = -1; } else if (!s.pos.TryGet(id, out at)) at = -1; if ((uint)at >= (uint)l.Count || !ReferenceEquals(l[at], t)) { missed++; s.ok = false; return false; }
            int end = l.Count - 1; var last = l[end]; l[at] = last; l.RemoveAt(end); if (odd) s.odd.Remove(t); else s.pos.Remove(id); if (at != end) { if (s.Odd(last.thingIDNumber)) s.odd[last] = at; else s.pos.Set(last.thingIDNumber, at); } s.known = l.Count; s.version = versionOf(l); moved++; return true;
        }
    }
}
