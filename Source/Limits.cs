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
    // The game's own limits, as settings. All of them start at the game's values, and nothing in a tick changes with any of them.
    //  - Ticks a second: 360 at the third speed (900 at the developers' fourth). A normal colony reaches that long before the computer is busy. Twice, four times, or as many as fit.
    //  - Without a limit every picture would wait for 45 ms of ticks (about 18 pictures a second). So the ticks get what is left of a picture's time at the rate asked for.
    //  - Time for ticks before the next picture: 45 ms, or up to 90.
    //  - The game goes back to normal speed for a while when there is danger. That can be left out.
    //  - People in view are brought up to date every 1 to 5 ticks, by zoom, all others every 15. At the highest speeds several ticks pass between two pictures, so nobody sees the
    //    ticks in between. If asked for, people in view are treated like all others then.
    public static class Limits
    {
        // set by the benchmark for one run; -1 = as in the settings
        public static int ForceSpeed = -1, ForcePictures = -1, ForceTickMs = -1, ForceView = -1;
        static PlaidSettings S => PlaidMod.Settings;
        public static int Speed => ForceSpeed >= 0 ? ForceSpeed : S.limitSpeed;                 // 1 the game's own, 2, 4; 0 no limit
        static int Pictures => ForcePictures >= 0 ? ForcePictures : S.limitPictures; static int TickMs => ForceTickMs >= 0 ? ForceTickMs : S.limitTickMs;
        static bool Fast { get { var t = Find.TickManager; return t != null && t.CurTimeSpeed >= TimeSpeed.Superfast; } }
        public static void Reset() { ForceSpeed = ForcePictures = ForceTickMs = ForceView = -1; }

        static long began, ended; static double others = 10; static float budget = 45.4545441f;
        // how long ticks may go on before this picture; asked after every tick
        internal static float Milliseconds(float usual) => budget;
        static void Frame()
        {
            const float usual = 45.4545441f; if (!Fast) { budget = usual; began = 0; return; } float most = LongTicks.Force ? usual * 2f : TickMs <= 45 ? usual : TickMs; if (Speed != 0) { budget = most; began = 0; return; }
            // everything but the ticks took this long in the last pictures (waiting for the screen is in it, but with this many ticks there is hardly any)
            long now = Stopwatch.GetTimestamp(); if (began != 0 && ended > began) { double o = (now - ended) * 1e3 / Stopwatch.Frequency; if (o < 200) others += (o - others) * 0.15; } began = now;
            budget = Mathf.Clamp((float)(1000.0 / Math.Max(5, Pictures) - others), 5f, most);
        }
        [HarmonyPatch(typeof(TickManager), nameof(TickManager.TickManagerUpdate))]
        static class Patch_Update { [HarmonyPriority(Priority.First)] static void Prefix() => Frame(); [HarmonyPriority(Priority.Last)] static void Postfix() { if (began != 0) ended = Stopwatch.GetTimestamp(); } }

        // Only the ticks go faster. How things look (panning clouds, the pitch of sounds) follows the game's own number.
        static float More(TickManager t)
        {
            float r = t.TickRateMultiplier; if (r <= 1f || t.CurTimeSpeed < TimeSpeed.Superfast) return r; int s = Speed; return s == 1 ? r : s == 0 ? Math.Max(r, 20000f) : r * s;
        }
        static readonly MethodInfo rate = AccessTools.PropertyGetter(typeof(TickManager), nameof(TickManager.TickRateMultiplier));
        [HarmonyPatch]
        static class Patch_Rate
        {
            static IEnumerable<MethodBase> TargetMethods() { yield return AccessTools.Method(typeof(TickManager), nameof(TickManager.TickManagerUpdate)); yield return AccessTools.PropertyGetter(typeof(TickManager), "CurTimePerTick"); }
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code) { int n = 0; foreach (var c in code) { if (c.Calls(rate)) { c.opcode = System.Reflection.Emit.OpCodes.Call; c.operand = AccessTools.Method(typeof(Limits), nameof(More)); n++; } yield return c; } if (n == 0) throw new Exception("the game's speed wasn't found"); }
        }

        [HarmonyPatch(typeof(TimeSlower), nameof(TimeSlower.ForcedNormalSpeed), MethodType.Getter)]
        static class Patch_Slower { static void Postfix(ref bool __result) { if (__result && S.limitNoSlow) __result = false; } }

        [HarmonyPatch(typeof(GenTicks), nameof(GenTicks.GetCameraUpdateRate))]
        static class Patch_View { static bool Prefix(ref int __result) { if (ForceView == 0 || ForceView < 0 && !S.limitView || !Fast) return true; __result = 15; return false; } static bool Prepare() => S.limitView || Queued(); }

        static bool Queued() { try { return Benchmark.BenchQueue.AnyPending(); } catch { return false; } }
        public static string Report() => (Speed == 1 ? "" : $"ticks a second: {(Speed == 0 ? $"no limit, {Pictures} pictures a second asked for" : Speed + " times the game's limit")}; ") + (TickMs > 45 ? $"up to {TickMs} ms of ticks a picture; " : "") + (ForceView == 1 || ForceView < 0 && S.limitView ? "people in view as out of view at the highest speeds; " : "");
    }

    // ------------------------------------------------------------------------------------------------------------
    // Never older than in the game. Three things that ticks ask about are worked out once for every picture (Map.MapUpdate), not in ticks: how bright the sky is, which wires and machines hang together, and the light of lamps, fires and lava.
    // The game lets at most twice its speed in ticks pass between two pictures (2 at normal speed, 12 at the third, 30 at the developers' fourth). Without the limit on ticks (above) it can be hundreds, and plants, moods, working speeds,
    // machines and whoever looks for a dark place would be told what is long gone. So when that many ticks have passed since the last time, these three are done between two ticks, in the game's order; with nothing changed that is a few questions.
    // Light goes further: if only a few lights have changed (Few), it is done right after the tick, so that whoever asks in the next one is told what is true now, as in the game at normal speed. Only when very many change at once (a huge fire) does it wait,
    // and then never longer than the game would.
    public static class UpToDate
    {
        sealed class Since { public int ticks; } static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Map, Since> since = new System.Runtime.CompilerServices.ConditionalWeakTable<Map, Since>();
        public static long looked, light, waited, power, longest; const int Few = 16;
        [HarmonyPatch(typeof(Map), nameof(Map.MapUpdate))] static class Patch_Picture { static void Postfix(Map __instance) => LightsFast.Done(__instance.glowGrid); static void Prefix(Map __instance) { var n = since.GetOrCreateValue(__instance); if (n.ticks > longest) longest = n.ticks; n.ticks = 0; } }
        [HarmonyPatch(typeof(TickManager), nameof(TickManager.DoSingleTick))] static class Patch_Tick { static void Postfix(TickManager __instance) => After(Find.Maps, Math.Max(2, (int)(__instance.TickRateMultiplier * 2f))); }
        internal static void After(List<Map> maps, int most)
        {
            for (int i = 0; i < maps.Count; i++)
            {
                var m = maps[i]; var n = since.GetOrCreateValue(m); var g = m.glowGrid; bool due = ++n.ticks >= most;
                if (due)
                {
                    if (n.ticks > longest) longest = n.ticks; n.ticks = 0; looked++; m.skyManager.curSkyGlowInt = m.skyManager.CurrentSkyTarget().glow;
                    if (((System.Collections.ICollection)(object)m.powerNetManager.delayedActions).Count != 0) { m.powerNetManager.UpdatePowerNetsAndConnections_First(); power++; }
                }
                if (!(g.anyDirtyLight || g.anyDirtyCell) || !g.hasRunInitially) continue; if (!due && (!LightsFast.Live || LightsFast.Waiting(g) > Few)) { waited++; continue; } g.GlowGridUpdate_First(); LightsFast.Done(g); light++;
            }
        }
        public static void Zero() => looked = light = waited = power = longest = 0;
        public static string Report() => looked + light == 0 ? "" : $"sky, wires and light brought up to date between two pictures: light {light:N0} times ({waited:N0} times it waited because very many had changed), sky {looked:N0}, wires {power:N0}; never more than {longest:N0} ticks old\n";
    }

    // ------------------------------------------------------------------------------------------------------------
    // How much of everything there is, by the player's choice; 100% is the game's own amount and changes nothing. What is there already stays.
    public static class Density
    {
        static PlaidSettings S => PlaidMod.Settings; static readonly System.Random dice = new System.Random();      // not the game's dice: they go on as if nothing had been left out
        public static long filthLeft, fleckLeft;

        [HarmonyPatch(typeof(WildPlantSpawner), nameof(WildPlantSpawner.CurrentPlantDensityFactor), MethodType.Getter)]
        static class Patch_Plants { static void Postfix(ref float __result) { int p = S.densityPlants; if (p != 100) __result *= p / 100f; } }

        [HarmonyPatch(typeof(WildAnimalSpawner), "DesiredAnimalDensity", MethodType.Getter)]
        static class Patch_Animals { static void Postfix(ref float __result) { int p = S.densityAnimals; if (p != 100) __result *= p / 100f; } }

        [HarmonyPatch(typeof(GenStep_RockChunks), nameof(GenStep_RockChunks.Generate))]
        static class Patch_Rocks
        {
            static float Share(float usual) => S.densityRocks == 100 ? usual : usual * S.densityRocks / 100f;
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
            {
                int n = 0; foreach (var c in code) { yield return c; if (c.opcode == System.Reflection.Emit.OpCodes.Ldc_R4 && c.operand is float f && Math.Abs(f - 0.006f) < 1e-6f) { n++; yield return new CodeInstruction(System.Reflection.Emit.OpCodes.Call, AccessTools.Method(typeof(Patch_Rocks), nameof(Share))); } }
                if (n != 1) Log.Message("[Gone to Plaid] The slider for loose rocks has no effect: the game's code looks different (" + n + " places).");
            }
        }

        // ruins and what lies around them: those that are scattered by number get fewer, those drawn as rectangles lose some of the rectangles
        static bool Ruin(GenStep g) { var n = g.GetType().Name; return n.Contains("Ruin") || n.Contains("Shrine") || n.Contains("ScatterAncient") || n.Contains("MechanoidRemains") || n.Contains("Debris"); }
        [HarmonyPatch(typeof(GenStep_Scatterer), "CalculateFinalCount")]
        static class Patch_Scattered { static void Postfix(GenStep_Scatterer __instance, ref int __result) { int p = S.densityRuins; if (p != 100 && __result > 0 && Ruin(__instance)) { float x = __result * p / 100f; __result = (int)x + (dice.NextDouble() < x - (int)x ? 1 : 0); } } }
        [HarmonyPatch]
        static class Patch_Drawn
        {
            static IEnumerable<MethodBase> TargetMethods() => typeof(GenStep_BaseRuins).AllSubclasses().Concat(new[] { typeof(GenStep_BaseRuins) }).Select(t => (MethodBase)AccessTools.DeclaredMethod(t, "GetRects")).Where(m => m != null && !m.IsAbstract);
            static void Postfix(ref IEnumerable<CellRect> __result) { int p = S.densityRuins; if (p < 100 && __result != null) __result = __result.Where(_ => dice.Next(100) < p); }
        }

        // plain stains only: blood, dirt, ash, vomit ... Spilled fuel and other stains with code of their own always come
        [HarmonyPatch(typeof(FilthMaker), nameof(FilthMaker.TryMakeFilth), new[] { typeof(IntVec3), typeof(Map), typeof(ThingDef), typeof(IEnumerable<string>), typeof(bool), typeof(Filth), typeof(FilthSourceFlags) }, new[] { ArgumentType.Normal, ArgumentType.Normal, ArgumentType.Normal, ArgumentType.Normal, ArgumentType.Normal, ArgumentType.Out, ArgumentType.Normal })]
        static class Patch_Filth
        {
            static bool Prefix(Map __1, ThingDef __2, ref Filth __5, ref bool __result)
            {
                int p = S.densityFilth; if (p >= 100 || __2 == null || __2.thingClass != typeof(Filth) || Current.ProgramState != ProgramState.Playing || MapGenerator.mapBeingGenerated != null) return true;
                if (dice.Next(100) < p) return true; __5 = null; __result = false; filthLeft++; return false;
            }
        }

        // smoke, dust and sparks that fly by themselves; marks that tell the player something always come
        [HarmonyPatch(typeof(FleckManager), nameof(FleckManager.CreateFleck))]
        static class Patch_Flecks { static bool Prefix(ref FleckCreationData __0) { int p = S.densitySmoke; if (p >= 100 || __0.def == null || __0.def.fleckSystemClass != typeof(FleckSystemThrown) || dice.Next(100) < p) return true; fleckLeft++; return false; } }

        public static string Report() { var l = new List<string>(); void A(int v, string n) { if (v != 100) l.Add($"{n} {v}%"); } A(S.densityPlants, "plants"); A(S.densityAnimals, "animals"); A(S.densityRocks, "loose rocks"); A(S.densityRuins, "ruins"); A(S.densityFilth, "blood and dirt"); A(S.densitySmoke, "smoke and sparks"); return l.Count == 0 ? "" : "amounts chosen by the player: " + string.Join(", ", l) + (filthLeft + fleckLeft > 0 ? $"; left out so far {filthLeft:N0} stains, {fleckLeft:N0} puffs" : ""); }
    }
}
