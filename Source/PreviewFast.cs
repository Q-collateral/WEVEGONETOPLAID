using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace GoneToPlaid
{
    // Map Preview, the picture: when the ground is there, it looks up the color of every tile and then puts light and shadow at the edges of the rock, one tile after the other. A window for choosing another map
    // makes 18 of them and more, each as large as the map. A tile's color depends on nothing but the tile, and the edges only on the tiles above and below: all rows at once, and all columns.
    public static class PreviewFast
    {
        static bool looked, inside; static MethodBase draw, edges; static string why = ""; public static long pictures; public static double ms; static AccessTools.FieldRef<object, object> resultOf; static AccessTools.FieldRef<object, bool> trueColors; static FieldInfo pixels; static MethodInfo size, wide, invalidGet, invalidSet; static Func<IReadOnlyDictionary<string, Color>> plain, real; static Color missing, stone, light, shadow, cave;
        internal static void Zero() { pictures = 0; ms = 0; } public static string Report() => why != "" ? "; pictures of maps: " + why : pictures == 0 ? "" : $"; pictures of maps {pictures} ({ms:0} ms)";
        internal static void PutIn(Harmony h)
        {
            if (!PlaidMod.Settings.speedMaking) return; if (inside && Harmony.GetPatchInfo(draw)?.Owners.Contains(h.Id) != true) inside = looked = false; if (looked) return; var g = AccessTools.TypeByName("MapPreview.MapPreviewGenerator"); if (g == null) return; looked = true; why = "";
            try
            {
                var s = g.GetNestedType("PreviewTextureGenStep", AccessTools.all); var r = AccessTools.TypeByName("MapPreview.MapPreviewResult"); var t = AccessTools.TypeByName("MapPreview.TrueTerrainColors"); draw = AccessTools.DeclaredMethod(s, "Generate"); edges = AccessTools.DeclaredMethod(g, "AddBevelToSolidStone"); ulong a = IslandsFast.Print(draw), b = IslandsFast.Print(edges);
                if (a != Known[0] || b != Known[1]) { why = $"this version of Map Preview isn't known ({a:x16} {b:x16})"; return; }
                resultOf = AccessTools.FieldRefAccess<object>(s, "_result"); trueColors = AccessTools.FieldRefAccess<bool>(s, "_useTrueTerrainColors"); pixels = AccessTools.Field(r, "Pixels"); size = AccessTools.PropertyGetter(r, "MapSize"); wide = AccessTools.PropertyGetter(r, "TextureSize"); invalidGet = AccessTools.PropertyGetter(r, "InvalidCells"); invalidSet = AccessTools.PropertySetter(r, "InvalidCells");
                var f = AccessTools.Field(t, "DefaultColors"); plain = () => (IReadOnlyDictionary<string, Color>)f.GetValue(null); real = AccessTools.MethodDelegate<Func<IReadOnlyDictionary<string, Color>>>(AccessTools.PropertyGetter(t, "TrueColors")); Color C(string n) => (Color)AccessTools.Field(g, n).GetValue(null); missing = C("MissingTerrainColor"); stone = C("SolidStoneColor"); light = C("SolidStoneHighlightColor"); shadow = C("SolidStoneShadowColor"); cave = C("CaveColor");
                if (pixels == null || size == null || wide == null || invalidGet == null || invalidSet == null) throw new Exception("its result looks different"); h.Patch(draw, prefix: new HarmonyMethod(typeof(PreviewFast), nameof(DrawAll))); h.Patch(edges, prefix: new HarmonyMethod(typeof(PreviewFast), nameof(EdgesAll))); inside = true; var whole = AccessTools.DeclaredMethod(g, "GeneratePreview"); var hand = AccessTools.DeclaredMethod(r, "CopyToTexture", new[] { typeof(Texture2D) }); if (hand != null && !Optimizations.OthersPatch(hand)) h.Patch(hand, prefix: new HarmonyMethod(typeof(PreviewFast), nameof(Hand))); if (whole != null) h.Patch(whole, prefix: new HarmonyMethod(typeof(MapTimes), nameof(MapTimes.PreviewStarts)), finalizer: new HarmonyMethod(typeof(MapTimes), nameof(MapTimes.PreviewEnds)));
            }
            catch (Exception e) { inside = false; why = (e.InnerException ?? e).Message; Log.Warning("[Gone to Plaid] Pictures of Map Preview: " + why + ". It draws them itself."); }
        }
        internal static readonly ulong[] Known = { 0x86711eb20e1ee462, 0xb686857245efa60c };

        static bool DrawAll(object __instance, Map __0)
        {
            if (Making.OffHere || __0.Size.y != 1) return true; var sw = Stopwatch.StartNew(); var r = resultOf(__instance); var p = (Color[])pixels.GetValue(r); int row = ((IntVec2)wide.Invoke(r, null)).x, w = __0.Size.x, h = __0.Size.z; if (p == null || row < w || (long)row * h > p.Length) return true;
            if (PreviewRows.Seen(w, h, out int first, out int behind)) { first = Math.Max(0, first - 1); behind = Math.Min(h, behind + 1); } var colors = trueColors(__instance) ? real() : plain(); var ground = __0.terrainGrid; var high = MapGenerator.Elevation; var caves = MapGenerator.Caves; int bad = 0; Color none = Color.black;
            WorkScheduler.For(behind - first, 4, (a, b) =>
            {
                a += first; b += first; TerrainDef last = null; Color c = default; bool river = false; int empty = 0; for (int z = a; z < b; z++) for (int x = 0, i = z * row; x < w; x++, i++)
                {
                    var at = new IntVec3(x, 0, z); var t = ground.TerrainAt(at); if (t == null) { p[i] = none; empty++; continue; }
                    if (!ReferenceEquals(t, last)) { last = t; river = t.IsRiver; if (!colors.TryGetValue(t.defName, out c)) c = missing; }
                    p[i] = (double)high[at] >= 0.7 && !river ? caves[at] > 0f ? cave : stone : c;
                }
                if (empty > 0) System.Threading.Interlocked.Add(ref bad, empty);
            });
            if (bad > 0) invalidSet.Invoke(r, new object[] { (int)invalidGet.Invoke(r, null) + bad }); ms += sw.Elapsed.TotalMilliseconds; return false;
        }
        // handing the picture to the window, on the game's own thread: of a map with floors only the rows that are shown
        static Color32[] part; static bool Hand(object __instance, Texture2D __0)
        {
            if (Making.Off || __0 == null) return true; var p = (Color[])pixels.GetValue(__instance); var s = (IntVec2)size.Invoke(__instance, null); if (p == null || __0.width < s.x || p.Length != __0.width * __0.height || !PreviewRows.Seen(s.x, s.z, out int first, out int behind) || behind > __0.height) return true;
            int row = __0.width, rows = behind - first; if (part == null || part.Length != rows * row) part = new Color32[rows * row]; var q = part; WorkScheduler.For(rows, 16, (a, b) => { for (int i = a * row, e = b * row, j = (first + a) * row; i < e; i++, j++) q[i] = p[j]; }); __0.SetPixels32(0, first, row, rows, q); return false;
        }
        static bool EdgesAll(object __0)
        {
            if (Making.Off) return true; var sw = Stopwatch.StartNew(); var p = (Color[])pixels.GetValue(__0); var s = (IntVec2)size.Invoke(__0, null); int row = ((IntVec2)wide.Invoke(__0, null)).x, w = s.x, h = s.z; if (p == null || row < w || (long)row * h > p.Length) return true;
            PreviewRows.Seen(w, h, out int first, out int behind); int low = Math.Max(1, first), high = Math.Min(h - 1, behind);
            // up through the rows in stripes of columns: each column in the same order as before
            WorkScheduler.For((w + 63) / 64, 1, (a, b) => { int x0 = a * 64, x1 = Math.Min(w, b * 64); for (int z = low; z < high; z++) for (int x = x0, i = z * row + x0; x < x1; x++, i++) if (p[i] == stone) { if (!(p[i + row] == stone)) p[i] = light; else { var u = p[i - row]; if (!(u == stone || u == light || u == shadow)) p[i] = shadow; } } });
            pictures++; ms += sw.Elapsed.TotalMilliseconds; return false;
        }
    }
}
