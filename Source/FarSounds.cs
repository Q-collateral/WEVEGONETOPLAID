using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Verse;
using Verse.Sound;
using GoneToPlaid.Benchmark;

namespace GoneToPlaid
{
    // Sounds that go on: steam geysers, fires, machines, animals. Of each kind only the few nearest to the camera are heard (SoundDef.maxVoices), all others are silent. To know which, the game puts all of them in order by their distance, each picture and each time
    // a new one starts, and asks the engine for both places at every comparison; and the silent ones go on starting and ending their samples. With the 4,016 geysers of a 7000 x 7000 map that was 4.3 ms a tick and 4.7 ms a picture.
    //  - The nearest ones are picked in one pass, with each distance asked for once.
    //  - When a sound starts, only that one is judged, by how far the farthest one heard was. All are judged again before the next picture, before anything is made louder or quieter. So what is heard is the same.
    //  - A silent one rests: its samples are given back, and it starts them again as soon as it is among the nearest.
    public static class FarSounds
    {
        sealed class Kind { public readonly List<Sustainer> all = new List<Sustainer>(); public float[] far = new float[8]; public int[] who = new int[8]; public float edge = float.PositiveInfinity; public int seen; }
        static readonly Dictionary<SoundDef, Kind> kinds = new Dictionary<SoundDef, Kind>(); static readonly List<Kind> used = new List<Kind>(); static bool late; static int round;
        public static long passes, sounds, started, rested, asleep; public static string problem = "";
        public static void Zero() { passes = sounds = started = rested = asleep = 0; } public static void Forget() { kinds.Clear(); used.Clear(); late = false; }
        static bool On => problem == "" && MapWork.Has(MapWork.Sounds) && MapWork.Has(MapWork.Sustain) && !others(); static int othersAt = -1; static bool o;
        static bool others() { int t = UnityEngine.Time.frameCount / 600; if (othersAt != t) { othersAt = t; o = Optimizations.OthersPatch(AccessTools.Method(typeof(SustainerManager), nameof(SustainerManager.UpdateAllSustainerScopes))) || Optimizations.OthersPatch(AccessTools.Method(typeof(SustainerScopeFader), nameof(SustainerScopeFader.SustainerScopeUpdate))); } return o; }

        static void All(List<Sustainer> list)
        {
            passes++; round++; used.Clear(); for (int i = 0; i < list.Count; i++) { var s = list[i]; if (!kinds.TryGetValue(s.def, out var k)) kinds[s.def] = k = new Kind(); if (k.seen != round) { k.seen = round; k.all.Clear(); used.Add(k); } k.all.Add(s); } sounds += list.Count; late = false;
            foreach (var k in used)
            {
                var a = k.all; int most = a[0].def.maxVoices, n = a.Count; k.edge = float.PositiveInfinity; if (n - most < 0 || n == most) { foreach (var s in a) s.scopeFader.inScope = true; a.Clear(); continue; }
                // (as in the game: also with no voice allowed the nearest one is heard)
                int keep = Math.Max(1, most), h = 0; if (k.far.Length < keep) { k.far = new float[keep]; k.who = new int[keep]; } var far = k.far; var who = k.who;
                for (int i = 0; i < n; i++) { a[i].scopeFader.inScope = false; float d = a[i].CameraDistanceSquared; if (h == keep && !(d < far[h - 1])) continue; int at = h < keep ? h++ : h - 1; while (at > 0 && far[at - 1] > d) { far[at] = far[at - 1]; who[at] = who[at - 1]; at--; } far[at] = d; who[at] = i; }
                for (int i = 0; i < h; i++) a[who[i]].scopeFader.inScope = true; k.edge = far[h - 1]; foreach (var s in a) if (!s.scopeFader.inScope) s.scopeFader.inScopePercent = 0f; a.Clear();
            }
        }
        [HarmonyPatch(typeof(SustainerManager), nameof(SustainerManager.UpdateAllSustainerScopes))]
        static class Patch_All { static bool Prefix(List<Sustainer> ___allSustainers) { if (!On) return true; try { All(___allSustainers); return false; } catch (Exception e) { problem = e.Message; Log.Warning("[Gone to Plaid] Sounds: the game's way from now on (" + e.Message + ")."); return true; } } }
        // a new one
        static void Started(SustainerManager m, Sustainer s)
        {
            if (!On) { m.UpdateAllSustainerScopes(); return; } started++; late = true; if (kinds.TryGetValue(s.def, out var k) && k.edge < float.PositiveInfinity && !(s.CameraDistanceSquared < k.edge)) { s.scopeFader.inScope = false; s.scopeFader.inScopePercent = 0f; }
        }
        [HarmonyPatch(typeof(Sustainer), MethodType.Constructor, typeof(SoundDef), typeof(SoundInfo))]
        static class Patch_New
        {
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code) => Crowd.Replace(code, "a new sound", (AccessTools.Method(typeof(SustainerManager), nameof(SustainerManager.UpdateAllSustainerScopes)), new[] { new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(FarSounds), nameof(Started))) }));
        }
        [HarmonyPatch(typeof(SustainerManager), nameof(SustainerManager.SustainerManagerUpdate))]
        static class Patch_Before { static void Prefix(SustainerManager __instance) { if (late && On) __instance.UpdateAllSustainerScopes(); } }
        // the silent ones
        static readonly AccessTools.FieldRef<SubSustainer, List<SampleSustainer>> samples = AccessTools.FieldRefAccess<SubSustainer, List<SampleSustainer>>("samples");
        static void Sub(SubSustainer s)
        {
            var f = s.parent.scopeFader; if (f.inScope || f.inScopePercent > 0f || !On) { s.SubSustainerUpdate(); return; } asleep++; if (samples(s).Count > 0) { rested++; s.Cleanup(); }
        }
        [HarmonyPatch(typeof(Sustainer), nameof(Sustainer.SustainerUpdate))]
        static class Patch_Sub { static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code) => Crowd.Replace(code, "sounds that go on", (AccessTools.Method(typeof(SubSustainer), nameof(SubSustainer.SubSustainerUpdate)), new[] { new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(FarSounds), nameof(Sub))) })); }
        public static string Report() => problem != "" ? "sounds that go on: the game's way (" + problem + ")" : passes == 0 ? "" : $"sounds that go on: {sounds / (double)passes:N0} at a time, the nearest picked {passes:N0} times, {started:N0} started without looking at all others; silent ones passed by {asleep:N0} times, {rested:N0} put to rest";
    }

    // After its ticks and before a picture the game goes through every person and animal on the map: those in view get the place where they are drawn, and all of them are turned to where they go or look. On a 7000 x 7000 map with 15,900 of them that was 12.5 ms
    // a picture, nearly all for animals nobody sees. Here the table of pawns says who is in view (their places lie side by side); they are done in every picture, the others in turns, every sixteenth picture. Where somebody out of view looks matters to nobody until he is seen.
    public static class SeenPawns
    {
        public static long pictures, seen, inTurn; static Pawn[] got = new Pawn[4096]; static int turn; const int Turns = 16; public static void Zero() => pictures = seen = inTurn = 0;
        static readonly Type plain = typeof(Pawn); static readonly MethodInfo each = AccessTools.Method(typeof(Pawn), nameof(Pawn.ProcessPostTickVisuals)); static bool others; static int othersAt = -1;
        static bool Others() { int t = UnityEngine.Time.frameCount / 600; if (othersAt != t) { othersAt = t; others = Optimizations.OthersPatch(each, ModCompat.For.Moving); } return others; }
        // As above, So below II draws the floors below the one looked at as well: whoever is over or under the view counts as in view
        static int slot, from, to; static void Lane(Map m, CellRect view) { slot = PlantsFast.SlotOf(m); if (slot <= 0) return; int f = Math.Max(0, view.CenterCell.z) / slot; from = view.minZ - f * slot; to = view.maxZ - f * slot; }
        static bool Below(IntVec3 c, CellRect view) => slot > 0 && c.x >= view.minX && c.x <= view.maxX && c.z % slot >= from && c.z % slot <= to;
        [HarmonyPatch(typeof(PostTickVisuals), nameof(PostTickVisuals.ProcessPostTickVisuals))]
        static class Patch_After
        {
            static bool Prepare() => PlaidMod.Settings.speedTurning;
            [HarmonyPriority(Priority.Low)]
            static bool Prefix(Map ___map)
            {
                if (!MapWork.Has(MapWork.Turning) || !MapWork.Has(MapWork.View) || Others()) return true; int ticks = Find.TickManager.TicksThisFrame; if (ticks <= 0) return false; var all = ___map.mapPawns.AllPawnsSpawned; int n = all.Count; if (n < 200) return true;
                var view = Find.CameraDriver.CurrentViewRect.ExpandedBy(3); int k = PawnStates.Around(___map, view.minX, view.minZ, view.maxX, view.maxZ, got, int.MaxValue); if (k < 0) { if (got.Length < n) got = new Pawn[n * 2]; k = 0; for (int i = 0; i < n; i++) { var p = all[i]; if (view.Contains(p.Position)) got[k++] = p; } }
                pictures++; seen += k; Lane(___map, view); for (int i = 0; i < k; i++) { got[i].ProcessPostTickVisuals(ticks, view); got[i] = null; }
                turn = (turn + 1) % Turns; for (int i = turn; i < n; i += Turns) { var p = all[i]; if (!view.Contains(p.Position) && p.GetType() == plain && !Below(p.Position, view)) { p.ProcessPostTickVisuals(ticks, view); inTurn++; } }
                // (vehicles turn in a way of their own, and people on other floors may be seen: all of them in every picture)
                for (int i = 0; i < n; i++) { var p = all[i]; if (p.GetType() == plain && (slot <= 0 || !Below(p.Position, view)) || view.Contains(p.Position)) continue; p.ProcessPostTickVisuals(ticks, view); seen++; } return false;
            }
        }
        public static string Report() => pictures == 0 ? "" : $"pawns made ready for a picture: {pictures:N0} pictures, {seen / (double)pictures:N0} in view each time, {inTurn / (double)pictures:N0} others in turn";
    }
}
