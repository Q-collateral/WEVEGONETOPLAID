using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Verse;

namespace GoneToPlaid
{
    // Vanilla Factions Expanded - Empire: when a map is ready it asks every room what it is used for, to find ballrooms and galleries. For that the game works out all the values of all rooms, caves and ruins included: 13 s on a map with
    // 16 floors and 4,000 rooms. A ballroom has a musical instrument in it and a gallery at least four works of art, so only rooms with one of these are asked. The other rooms are worked out when somebody wants to know, as always.
    public static class RoomsAsked
    {
        static MethodInfo of; static FieldInfo balls, galleries; static RoomRoleDef ball, gallery; public static long asked, left; static bool off;
        [HarmonyPatch]
        static class Patch_Ready
        {
            static bool Prepare() { if (!PlaidMod.Settings.speedModPlay) return false; if (of != null) return true; var t = Named.Type("VFEEmpire.MapComponent_RoyaltyTracker"); var m = t == null ? null : AccessTools.DeclaredMethod(t, "FinalizeInit"); if (m == null || IslandsFast.Print(m) != Code) return false; balls = AccessTools.Field(t, "Ballrooms"); galleries = AccessTools.Field(t, "Galleries"); if (balls?.FieldType != typeof(List<Room>) || galleries?.FieldType != typeof(List<Room>)) return false; foreach (var (n, code) in new[] { ("Ballroom", BallCode), ("Gallery", GalleryCode) }) { var w = AccessTools.DeclaredMethod(Named.Type("VFEEmpire.RoomRoleWorker_" + n), "GetScore"); if (w == null || IslandsFast.Print(w) != code) return false; } of = m; return true; }
            static MethodBase TargetMethod() => of;
            [HarmonyPriority(Priority.Last)]
            static bool Prefix(MapComponent __instance)
            {
                if (off || !Optimizations.Applied) return true; try
                {
                    ball ??= DefDatabase<RoomRoleDef>.GetNamedSilentFail("VFEE_Ballroom"); gallery ??= DefDatabase<RoomRoleDef>.GetNamedSilentFail("VFEE_Gallery"); if (ball == null || gallery == null || ball.workerClass?.Name != "RoomRoleWorker_Ballroom" || gallery.workerClass?.Name != "RoomRoleWorker_Gallery" || Harmony.GetPatchInfo(AccessTools.DeclaredMethod(ball.workerClass, "GetScore")) != null || Harmony.GetPatchInfo(AccessTools.DeclaredMethod(gallery.workerClass, "GetScore")) != null) return true;
                    var map = __instance.map; var may = new HashSet<Room>(); foreach (var kv in map.listerThings.listsByDef) { var c = kv.Key.thingClass; if (c == null || kv.Value.Count == 0 || !typeof(Building_MusicalInstrument).IsAssignableFrom(c) && !typeof(Building_Art).IsAssignableFrom(c)) continue; foreach (var t in kv.Value) if (t.Spawned) foreach (var p in t.OccupiedRect().ExpandedBy(1)) if (p.InBounds(map)) { var r = p.GetRegion(map, RegionType.Set_All)?.Room; if (r != null) may.Add(r); } }
                    var b = (List<Room>)balls.GetValue(__instance); var g = (List<Room>)galleries.GetValue(__instance); foreach (var r in map.regionGrid.AllRooms) { if (!may.Contains(r)) { left++; continue; } asked++; var role = r.Role; if (role == ball && !b.Contains(r)) b.Add(r); if (role == gallery && !g.Contains(r)) g.Add(r); } return false;
                }
                catch (Exception e) { off = true; Log.Warning("[Gone to Plaid] Looking for ballrooms in every room, as " + "Vanilla Factions Expanded - Empire does: " + e.Message); return true; }
            }
        }
        const ulong Code = 0xe5b9499276245a9c, BallCode = 0xb8888660a85ceceb, GalleryCode = 0xb5969bd55f1811eb;
    }
}
