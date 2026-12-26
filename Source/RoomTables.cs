using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using Verse;

namespace GoneToPlaid
{
    // One table for each room. What the whole room has in common stands at its head (who owns it, for now), in front of its tiles.
    //
    // The game works out who owns a room each time somebody asks: it collects everything in the room twice, picks out the beds and looks who they
    // belong to. A jealous colonist asks that about the bedroom of everybody in the colony, again and again. Owners don't change because somebody
    // walks in or out. They change when a bed is given to somebody or taken away, when a bed is put up or removed, and when the room itself becomes
    // another one (walls, its use). So the answer stays at the head of the table until one of those happens.
    public static class RoomTables
    {
        sealed class Head { public Pawn[] owners; public int at = -1; }
        static readonly ConditionalWeakTable<Room, Head> heads = new ConditionalWeakTable<Room, Head>();
        static int beds;                            // goes up when any bed or its owners change
        [ThreadStatic] static bool inside;
        public static bool Check; public static long asked, atOnce, compared, wrong, trimmed; static string first = "";
        public static void Zero() { asked = atOnce = compared = wrong = trimmed = 0; first = ""; }
        public static string Report() => $"who owns a room: asked {asked:N0} times, {atOnce:N0} answered from its table; lists of things made small again {trimmed:N0}" + (compared > 0 ? $"; compared {compared:N0}, different {wrong:N0} {first}" : "");
        public static void Changed() { beds++; }

        [HarmonyPatch(typeof(Room), nameof(Room.Owners), MethodType.Getter)]
        static class Patch_Owners
        {
            static bool Prefix(Room __instance, ref IEnumerable<Pawn> __result)
            {
                if (inside || !MapWork.Has(MapWork.Rooms)) return true; asked++; var h = heads.GetOrCreateValue(__instance);
                if (h.at == beds && !__instance.statsAndRoleDirty) { atOnce++; if (Check) Same(__instance, h); __result = h.owners; return false; }
                int was = beds; h.owners = Game(__instance); h.at = __instance.statsAndRoleDirty ? -1 : was; Small(__instance); __result = h.owners; return false;
            }
        }
        static Pawn[] Game(Room r) { inside = true; try { return r.Owners.ToArray(); } finally { inside = false; } }
        static void Same(Room r, Head h) { compared++; var g = Game(r); bool same = g.Length == h.owners.Length; for (int i = 0; same && i < g.Length; i++) same = ReferenceEquals(g[i], h.owners[i]); if (same) return; if (wrong++ == 0) { first = $"room {r.ID}: {h.owners.Length} owners, the game {g.Length}"; Log.Warning("[Gone to Plaid] Who owns a room differs from the game's answer: " + first); } h.owners = g; }

        // the room is another one now, or is used for something else
        [HarmonyPatch(typeof(Room), nameof(Room.UpdateRoomStatsAndRole))]
        static class Patch_Use { static void Prefix(Room __instance) => Drop(__instance); static void Postfix(Room __instance) { Drop(__instance); Small(__instance); } }
        static void Drop(Room r) { if (heads.TryGetValue(r, out var h)) h.at = -1; }

        // a room that once held a great many things keeps a list of that size, and emptying it (twice for each question) takes as long as if it still did
        static void Small(Room r) { var s = r.uniqueContainedThingsSet; if (s.Count != 0) return; int size = s.EnsureCapacity(0); if (size > 4096 && size > 8 * r.uniqueContainedThings.Count) { s.TrimExcess(); trimmed++; } }

        [HarmonyPatch]
        static class Patch_Given
        {
            static readonly string[] names = { "SortAssignedPawns", "ForceAddPawn", "ForceRemovePawn", "TryAssignPawn", "TryUnassignPawn", "PostExposeData", "PostPostExposeData", "PostDeSpawn", "PostSwapMap" };
            static IEnumerable<MethodBase> TargetMethods() => typeof(CompAssignableToPawn).AllSubclasses().Where(t => typeof(CompAssignableToPawn_Bed).IsAssignableFrom(t)).Append(typeof(CompAssignableToPawn)).SelectMany(AccessTools.GetDeclaredMethods).Where(m => names.Contains(m.Name) && !m.IsAbstract && !m.IsGenericMethodDefinition);
            static void Postfix() => Changed();
        }
        [HarmonyPatch]
        static class Patch_Beds
        {
            static IEnumerable<MethodBase> TargetMethods() => new MethodBase[] { AccessTools.Method(typeof(Building_Bed), nameof(Building_Bed.SpawnSetup)), AccessTools.Method(typeof(Building_Bed), nameof(Building_Bed.DeSpawn)) };
            static void Postfix() => Changed();
        }
    }
}
