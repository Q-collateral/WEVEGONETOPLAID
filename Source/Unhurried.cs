using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;
using RimWorld;
using Verse;

namespace GoneToPlaid
{
    // At the highest speeds several ticks pass between two pictures, and some things are painted anew for every one of them though nobody can see the difference.
    //  - A square of the map where something was dropped, picked up or stained is made anew as a whole (every plant and wall in it). In a fight the same squares change in every picture.
    //    At top speed a square is made anew at most five times a second, unless something was built or taken down in it.
    //  - The small picture of a person (seen from far away) is painted anew whenever a wound, a weapon or a piece of clothing changes. At top speed at most every 0.4 s for each.
    //  At normal speed and while paused both come at once, as in the game. Ticks don't know of any of this.
    public static class Unhurried
    {
        const int SquareMs = 200, PictureMs = 400; public static long squares, squaresLater, pictures, picturesLater; public static void Zero() => squares = squaresLater = pictures = picturesLater = 0;
        static readonly long perMs = Stopwatch.Frequency / 1000; static bool Fast { get { var t = Find.TickManager; return t != null && t.CurTimeSpeed >= TimeSpeed.Superfast && t.TicksThisFrame >= 2 && Current.ProgramState == ProgramState.Playing; } }
        // something built, finished or torn down, a roof, a floor: seen at once
        static ulong AtOnce => MapMeshFlagDefOf.Buildings | MapMeshFlagDefOf.Terrain | MapMeshFlagDefOf.Roofs;
        sealed class Stamp { public long at; } static readonly ConditionalWeakTable<Section, Stamp> made = new ConditionalWeakTable<Section, Stamp>();
        [HarmonyPatch(typeof(Section), nameof(Section.TryUpdate))]
        static class Patch_Square
        {
            static bool Prepare() => PlaidMod.Settings.speedSquares;
            static bool Prefix(Section __instance, ref bool __result)
            {
                if (__instance.dirtyFlags == 0 || !MapWork.Has(MapWork.Squares) || !Fast || (__instance.dirtyFlags & AtOnce) != 0) return true; long now = Stopwatch.GetTimestamp(); if (made.TryGetValue(__instance, out var s)) { if (now - s.at < SquareMs * perMs) { squaresLater++; __result = false; return false; } s.at = now; } else made.Add(__instance, new Stamp { at = now });
                squares++; return true;
            }
        }
        sealed class Painted { public int pawn; public readonly long[] at = new long[8]; } static readonly ConditionalWeakTable<PawnTextureAtlasFrameSet, Painted> painted = new ConditionalWeakTable<PawnTextureAtlasFrameSet, Painted>(); static readonly AccessTools.FieldRef<PawnRenderer, Pawn> pawnOf = AccessTools.FieldRefAccess<PawnRenderer, Pawn>("pawn");
        [HarmonyPatch(typeof(PawnRenderer), "GetBlitMeshUpdatedFrame")]
        static class Patch_Picture
        {
            static bool Prepare() => PlaidMod.Settings.speedPawnDraws;
            static bool Prefix(PawnRenderer __instance, PawnTextureAtlasFrameSet __0, Rot4 __1, PawnDrawMode __2, ref Mesh __result)
            {
                int i = __0.GetIndex(__1, __2); if (!__0.isDirty[i] || !MapWork.Has(MapWork.PawnDraws) || !Fast) return true; long now = Stopwatch.GetTimestamp(); int id = pawnOf(__instance).thingIDNumber; var p = painted.GetOrCreateValue(__0); if (p.pawn != id) { p.pawn = id; Array.Clear(p.at); }
                if ((uint)i < 8u && p.at[i] != 0 && now - p.at[i] < PictureMs * perMs) { picturesLater++; __result = __0.meshes[i]; return false; } if ((uint)i < 8u) p.at[i] = now; pictures++; return true;
            }
        }
        public static string Report() => $"at top speed: squares made anew {squares:N0}, left for a later picture {squaresLater:N0}; small pictures of people painted {pictures:N0}, left for later {picturesLater:N0}";
    }

    // ------------------------------------------------------------------------------------------------------------
    // Names over things: for every name's background and line the engine asks its drawing library twice where the drawing area ends. While the names are drawn that never changes:
    // asked once for all of them.
    public static class NamesArea
    {
        static bool on, have; static Brutal.Numerics.float2 low, high; public static long asked, kept; public static string Problem = ""; public static void Zero() => asked = kept = 0;
        [HarmonyPatch(typeof(ThingOverlays), nameof(ThingOverlays.ThingOverlaysOnGUI))]
        static class Patch_Names { static bool Prepare() => PlaidMod.Settings.speedLabels; static void Prefix() { on = MapWork.Has(MapWork.Labels) && Crowd.OnMain; have = false; } static void Finalizer() => on = have = false; }
        static bool Have() { if (have) { kept++; return true; } asked++; return false; }
        static void Note(Brutal.Numerics.float2 a, Brutal.Numerics.float2 b) { if (!on) return; low = a; high = b; have = true; }
        [HarmonyPatch]
        static class Patch_Area
        {
            static MethodBase Target() { var t = Named.Type("RimWorldWaylith.Imgui.ImGuiGuiBackend"); return t == null ? null : AccessTools.Method(t, "DrawsNothing"); }
            static bool Prepare() => PlaidMod.Settings.speedLabels && Target() != null; static MethodBase TargetMethod() => Target();
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code, ILGenerator gen)
            {
                var l = code.ToList(); int a = l.FindIndex(c => c.operand is MethodInfo m && m.Name == "GetClipRectMin"), b = l.FindIndex(c => c.operand is MethodInfo m && m.Name == "GetClipRectMax"); if (a < 2 || b != a + 4 || !l[a + 1].IsStloc() || !l[b + 1].IsStloc() || !l[a - 2].IsLdarg(0) || !l[b - 2].IsLdarg(0)) throw new Exception("where the drawing area is asked for looks different");
                CodeInstruction Load(CodeInstruction st) => new CodeInstruction(OpCodes.Ldloc, (short)st.LocalIndex()); CodeInstruction F(OpCode o, string n) => new CodeInstruction(o, AccessTools.Field(typeof(NamesArea), n)); var done = gen.DefineLabel(); var ask = gen.DefineLabel(); if (b + 2 >= l.Count) throw new Exception("nothing after it"); l[b + 2].labels.Add(done);
                l.InsertRange(b + 2, new[] { Load(l[a + 1]), Load(l[b + 1]), new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(NamesArea), nameof(Note))) }); var first = new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(NamesArea), nameof(Have))) { labels = l[a - 2].labels }; l[a - 2].labels = new List<Label> { ask };
                l.InsertRange(a - 2, new[] { first, new CodeInstruction(OpCodes.Brfalse, ask), F(OpCodes.Ldsfld, nameof(low)), new CodeInstruction(OpCodes.Stloc, (short)l[a + 1].LocalIndex()), F(OpCodes.Ldsfld, nameof(high)), new CodeInstruction(OpCodes.Stloc, (short)l[b + 1].LocalIndex()), new CodeInstruction(OpCodes.Br, done) }); return l;
            }
        }
        public static string Report() => $"names over things: the drawing area asked for {asked:N0} times, known {kept:N0} times";
    }
}
