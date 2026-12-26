using System; using System.Collections.Generic; using System.Linq; using System.Reflection; using System.Runtime.CompilerServices; using HarmonyLib; using UnityEngine; using Unity.Collections; using Verse;

namespace GoneToPlaid
{
    // All lava of a map as one light. In the game every tile of lava is a light of its own, with a small picture of how far it shines; for each tile of the map these pictures are added up. But every tile of lava shines the
    // same: itself (distance 1), the four tiles beside it (2), the four at its corners (2.41) and the four that are two tiles away (3). It doesn't go into a wall, not through one, and not between two walls that touch at
    // a corner. So the light of a tile follows from the 13 tiles around it alone: how many of each kind are lava, and whether a wall is in between. Lava is a map of yes and no (TileMap), the 13 tiles are 13 bits of one number, and
    // the light for each of the 8,192 patterns is worked out once with the game's own way of adding, in the game's order, and nothing is kept for single tiles of lava. A wall that is built beside lava doesn't have to look through all lights for those of the lava any more either.
    public static class LavaLight
    {
        public sealed class Lake { public readonly TileMap lava; public readonly Color32[] sums = new Color32[8192]; public ColorInt colour; public long tiles; public Lake(int w, int h) => lava = new TileMap(w, h); }
        static readonly ConditionalWeakTable<GlowGrid, Lake> of = new ConditionalWeakTable<GlowGrid, Lake>(); internal static Lake Now; internal static GlowGrid NowGrid; public static bool GiveBack; public static long entered, removed, walls; const float Radius = 3f;
        public static string Report() => entered == 0 ? "" : $"lava as one light: {entered:N0} tiles entered, {removed:N0} taken out, {walls:N0} walls beside it"; public static void Zero() => entered = removed = walls = 0;
        static bool Wanted => PlaidMod.Settings.speedGlowGrid && AccessTools.Inner(typeof(GlowGrid), "CombineColorsJob") != null;
        // the lava goes back on the game's own list of lights
        internal static void Return(GlowGrid g) { var l = Of(g); if (l == null) return; bool was = GiveBack; GiveBack = true; try { of.Remove(g); int had = g.lights.Length; var t = l.lava; for (int i = t.Next(-1); i >= 0; i = t.Next(i)) g.RegisterTerrain(new IntVec3(i % t.w, 0, i / t.w)); var all = g.lights; int n = all.Length; if (had > 0 && n > had) { var copy = new Verse.Glow.GlowLight[n]; for (int i = 0; i < n; i++) copy[i] = all[i]; for (int i = 0; i < n; i++) all[i] = i < n - had ? copy[had + i] : copy[i - (n - had)]; } /* (before the lamps: that is where it was) */ } finally { GiveBack = was; } }
        static Lake Of(GlowGrid g) => of.TryGetValue(g, out var l) ? l : null;

        [HarmonyPatch(typeof(GlowGrid), nameof(GlowGrid.RegisterTerrain))]
        static class Patch_In
        {
            static bool Prepare() => Wanted;
            [HarmonyPriority(Priority.First)]
            static bool Prefix(GlowGrid __instance, IntVec3 __0)
            {
                var l = Of(__instance); if (l == null && (!Templates.On || GiveBack || GlowCombineFast.off || GlowCombineFast.problem.Length > 0)) return true; var m = __instance.map; var d = m.terrainGrid.TerrainAt(m.cellIndices.CellToIndex(__0)); if (d.glowRadius != Radius || m.Size.y != 1) return true;
                if (l == null) { l = new Lake(m.Size.x, m.Size.z) { colour = d.glowColor }; Sums(l); of.Add(__instance, l); } else if (l.colour != d.glowColor) return true;
                if (!l.lava.Inside(__0.x, __0.z)) return true; if (!l.lava.Has(__0.x, __0.z)) { l.lava.Add(__0.x, __0.z); l.tiles++; entered++; Around(__instance, m, __0); } return false;
            }
        }
        [HarmonyPatch(typeof(GlowGrid), nameof(GlowGrid.DeregisterTerrain))]
        static class Patch_Out { static bool Prepare() => Wanted; [HarmonyPriority(Priority.First)] static bool Prefix(GlowGrid __instance, IntVec3 __0) { var l = Of(__instance); if (l == null || !l.lava.Inside(__0.x, __0.z) || !l.lava.Has(__0.x, __0.z)) return true; l.lava.Take(__0.x, __0.z); l.tiles--; removed++; Around(__instance, __instance.map, __0); return false; } }
        // a wall beside the lava was built or taken away
        [HarmonyPatch(typeof(GlowGrid), "DirtyLightsAround")]
        static class Patch_Wall { static bool Prepare() => Wanted; static void Postfix(GlowGrid __instance, IntVec3 __0) { var l = Of(__instance); if (l == null || !__instance.hasRunInitially || !l.lava.Any(__0.x - 2, __0.z - 2, __0.x + 2, __0.z + 2)) return; walls++; Around(__instance, __instance.map, __0); } }
        static void Around(GlowGrid g, Map m, IntVec3 c) { if (!g.hasRunInitially) return; for (int z = Math.Max(0, c.z - 2); z <= Math.Min(m.Size.z - 1, c.z + 2); z++) for (int x = Math.Max(0, c.x - 2); x <= Math.Min(m.Size.x - 1, c.x + 2); x++) g.DirtyCell(new IntVec3(x, 0, z)); }

        // the light of the map is brought up to date: which lava belongs to it
        [HarmonyPatch(typeof(GlowGrid), nameof(GlowGrid.GlowGridUpdate_First))]
        static class Patch_Update
        {
            static bool Prepare() => Wanted;
            [HarmonyPriority(Priority.First)]
            static void Prefix(GlowGrid __instance)
            {
                var l = Of(__instance); if (l != null && (GiveBack || GlowCombineFast.off || GlowCombineFast.problem.Length > 0)) { Return(__instance); GiveBack = true; __instance.hasRunInitially = false; __instance.anyDirtyCell = true; l = null; }
                Now = l; NowGrid = __instance;
            }
            static void Finalizer() { Now = null; NowGrid = null; }
        }

        // brightness of the four kinds of tiles, and the sum for each pattern
        static Color32 One(ColorInt c, float distance) { float far = 1f / (distance * distance); float k = Mathf.Lerp(1f + -1f / Radius * distance, far, 0.4f); var s = c * k; s.a = 0; if (s.r <= 0 && s.g <= 0 && s.b <= 0) return default; s.ClampToNonNegative(); s.a = (int)distance; s.ProjectToColor32Fast(out Color32 o); return o; }
// The game adds light after light, and scales a sum that is too bright. So the order counts a little: row by row, as lava is entered when a map is made.
        static readonly int[] kindOf = { 3, 2, 1, 2, 3, 1, 0, 1, 3, 2, 1, 2, 3 };
        internal static void Sums(Lake l) { var kinds = new[] { One(l.colour, 1f), One(l.colour, 2f), One(l.colour, 2.41f), One(l.colour, 3f) }; for (int i = 1; i < 8192; i++) { int top = 31 - System.Numerics.BitOperations.LeadingZeroCount((uint)i); Color32 s = l.sums[i & ~(1 << top)]; GlowCombineFast.FastJob.AddColors(ref s, ref kinds[kindOf[top]], 0f); l.sums[i] = s; } }

        // the light of all lava on this tile; false: none
        internal static bool At(Lake l, int x, int z, in NativeBitArray wall, int w, out Color32 light)
        {
            var t = l.lava; ulong own = t.From(x - 2, z, 5), up = t.From(x - 1, z + 1, 3), down = t.From(x - 1, z - 1, 3), up2 = t.From(x, z + 2, 1), down2 = t.From(x, z - 2, 1); if ((own | up | down | up2 | down2) == 0) { light = default; return false; }
            int i = z * w + x; if (wall.IsSet(i)) { bool here = (own >> 2 & 1) != 0; light = here ? l.sums[1 << 6] : default; return here; } ulong k = down2 | down << 1 | own << 4 | up << 9 | up2 << 12;
            // what a wall beside this tile keeps away: the tile behind it, and a corner when both tiles beside that are walls
            bool east = x + 1 < w && wall.IsSet(i + 1), west = x > 0 && wall.IsSet(i - 1), north = z + 1 < t.h && wall.IsSet(i + w), south = z > 0 && wall.IsSet(i - w);
            if (east | west | north | south) { if (south) k &= ~1UL; if (west) k &= ~(1UL << 4); if (east) k &= ~(1UL << 8); if (north) k &= ~(1UL << 12); if (south && west) k &= ~(1UL << 1); if (south && east) k &= ~(1UL << 3); if (north && west) k &= ~(1UL << 9); if (north && east) k &= ~(1UL << 11); }
            light = l.sums[k]; return k != 0;
        }
    }
}
