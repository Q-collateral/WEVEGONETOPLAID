using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;
using PawnStates = GoneToPlaid.Benchmark.PawnStates;
using Matrix = System.Numerics.Matrix4x4;

namespace GoneToPlaid
{
    // Where can somebody lean out to shoot or be shot at? The game looks at the eight tiles around him, each one through the map's grids, and works
    // out the direction with a rotation in space and back. Asked twice for every target that is looked at. Here the nine tiles are read from the
    // grid of buildings in three rows, and the direction is read off the signs of the distance; straight up, down, left and right ask the game.
    public static class LeanTiles
    {
        public static long asked, open, compared, wrong; public static bool Check; static bool off; static string why = ""; static int othersAt = -1; static bool others, looked;
        public static void Zero() { asked = open = compared = wrong = 0; }
        static readonly MethodInfo target = AccessTools.Method(typeof(ShootLeanUtility), nameof(ShootLeanUtility.LeanShootingSourcesFromTo));
        static bool Usable()
        {
            if (!looked) { looked = true; var want = new[] { (0, 1), (1, 0), (0, -1), (-1, 0), (1, -1), (1, 1), (-1, 1), (-1, -1) }; var a = GenAdj.AdjacentCells; for (int i = 0; i < 8; i++) if (a.Length < 8 || a[i].x != want[i].Item1 || a[i].z != want[i].Item2 || a[i].y != 0) { off = true; why = "the tiles around are in another order than expected"; } }
            int f = Time.frameCount; if (othersAt < 0 || f - othersAt >= 600) { othersAt = f; others = Optimizations.OthersPatch(target); } return !off && !others;
        }
        [HarmonyPatch(typeof(ShootLeanUtility), nameof(ShootLeanUtility.LeanShootingSourcesFromTo))]
        static class Original { [HarmonyReversePatch] internal static void Call(IntVec3 a, IntVec3 b, Map map, List<IntVec3> l) => throw new NotImplementedException("stub"); }
        static bool Blocks(Building b) => b != null && !GenGrid.CanBeSeenOver(b);
        [HarmonyPatch(typeof(ShootLeanUtility), nameof(ShootLeanUtility.LeanShootingSourcesFromTo))]
        static class Patch
        {
            static bool Prepare() => PlaidMod.Settings.speedRanges;
            static bool Prefix(IntVec3 __0, IntVec3 __1, Map __2, List<IntVec3> __3)
            {
                if (!MapWork.Has(MapWork.Ranges) || !Usable()) return true; int w = __2.cellIndices.sizeX, h = __2.cellIndices.sizeZ, x = __0.x, z = __0.z; if (x < 1 || z < 1 || x >= w - 1 || z >= h - 1) return true;      // at the very edge the game looks for itself
                __3.Clear(); asked++; var g = __2.edificeGrid.innerArray; int at = z * w + x; if ((uint)(at - w - 1) >= (uint)g.Length || (uint)(at + w + 1) >= (uint)g.Length) return true;
                Building n = g[at + w], e = g[at + 1], s = g[at - w], o = g[at - 1], se = g[at - w + 1], ne = g[at + w + 1], nw = g[at + w - 1], sw = g[at - w - 1], me = g[at];
                int dx = __1.x - x, dz = __1.z - z; bool up, down, left, right; if (dx != 0 && dz != 0) { up = dz > 0; down = dz < 0; left = dx < 0; right = dx > 0; } else { float a = (__1 - __0).AngleFlat; up = a > 270f || a < 90f; down = a > 90f && a < 270f; left = a > 180f; right = a < 180f; }
                bool bn = Blocks(n), be = Blocks(e), bs = Blocks(s), bo = Blocks(o);
                if (bn | be | bs | bo)
                {
                    if (!be && (bn && !Blocks(ne) && up || bs && !Blocks(se) && down)) __3.Add(__0 + IntVec3.East);
                    if (!bo && (bn && !Blocks(nw) && up || bs && !Blocks(sw) && down)) __3.Add(__0 + IntVec3.West);
                    if (!bs && (bo && !Blocks(sw) && left || be && !Blocks(se) && right)) __3.Add(__0 + IntVec3.South);
                    if (!bn && (bo && !Blocks(nw) && left || be && !Blocks(ne) && right)) __3.Add(__0 + IntVec3.North);
                }
                else open++;
                if (!Blocks(me)) __3.Add(__0); var c = __2.coverGrid.innerArray;
                if (!bn && up && c[at + w] != null) __3.Add(__0 + IntVec3.North); if (!be && right && c[at + 1] != null) __3.Add(__0 + IntVec3.East); if (!bs && down && c[at - w] != null) __3.Add(__0 + IntVec3.South); if (!bo && left && c[at - 1] != null) __3.Add(__0 + IntVec3.West);
                if (Check || asked % 5000 == 1) Compare(__0, __1, __2, __3); return false;
            }
        }
        static readonly List<IntVec3> real = new List<IntVec3>();
        static void Compare(IntVec3 a, IntVec3 b, Map m, List<IntVec3> mine)
        {
            compared++; Original.Call(a, b, m, real); bool same = real.Count == mine.Count; for (int i = 0; same && i < real.Count; i++) same = real[i] == mine[i]; if (same) return;
            if (wrong++ == 0) Log.Warning($"[Gone to Plaid] Leaning out to shoot from {a} to {b}: {string.Join(" ", mine)}, the game says {string.Join(" ", real)}" + (Check ? "" : "; the game's way from now on")); mine.Clear(); mine.AddRange(real); if (!Check) { off = true; why = "it once gave another answer than the game"; }
        }
        public static string Report() => "places to lean out to: " + (!MapWork.Has(MapWork.Ranges) ? "the game's way" : off || others ? "the game's way, " + (off ? why : "another mod changes them") : $"{asked:N0} times, {open:N0} with nothing in the way around") + (compared > 0 ? $"; compared {compared:N0}, wrong {wrong}" : "") + $"; targets measured eight at a time: {PawnStates.rangeAsked:N0} times {AutoAttackInRange.atOnce:N0} targets, the list of targets written anew {PawnStates.rangeMade:N0} times";
    }

    // Two pawns on one tile are drawn a little apart. To know whether to move somebody, the game goes through everything that lies on the nine to
    // fifteen tiles around him, for every pawn it draws or that looks at someone. The table of pawns has all places in one row: one pass over it,
    // eight at a time, says who is there, and only they are looked at.
    public static class PeopleAround
    {
        public static long asked, alone, some, game, compared, wrong; public static bool Check; static readonly Pawn[] got = new Pawn[256]; static int othersAt = -1; static bool others;
        public static void Zero() { asked = alone = some = game = compared = wrong = 0; }
        static readonly MethodInfo standing = AccessTools.Method(typeof(PawnCollisionTweenerUtility), "GetPawnsStandingAtOrAboutToStandAt"), directly = AccessTools.Method(typeof(PawnCollisionTweenerUtility), "CanGoDirectlyToNextCell");
        internal static bool Usable() { if (!MapWork.Has(MapWork.Places) || !PlaidMod.Settings.speedPlaces || !PawnStates.On) return false; int f = Time.frameCount; if (othersAt < 0 || f - othersAt >= 600) { othersAt = f; others = Optimizations.OthersPatch(standing) || Optimizations.OthersPatch(directly); } return !others; }
        [HarmonyPatch]
        static class Standing0 { static MethodBase TargetMethod() => standing; [HarmonyReversePatch] internal static void Call(IntVec3 at, Map map, out int pawnsCount, out int pawnsWithLowerIdCount, out bool forPawnFound, Pawn forPawn) => throw new NotImplementedException("stub"); }
        [HarmonyPatch]
        static class Directly0 { static MethodBase TargetMethod() => directly; [HarmonyReversePatch] internal static bool Call(Pawn pawn) => throw new NotImplementedException("stub"); }

        [HarmonyPatch]
        static class Patch_Standing
        {
            static bool Prepare() => PlaidMod.Settings.speedPlaces; static MethodBase TargetMethod() => standing;
            static bool Prefix(IntVec3 __0, Map __1, ref int __2, ref int __3, ref bool __4, Pawn __5)
            {
                if (!Usable()) return true; int k = PawnStates.Around(__1, __0.x - 1, __0.z - 1, __0.x + 1, __0.z + 1, got); if (k < 0) { game++; return true; }
                asked++; if (k == 0 || k == 1 && ReferenceEquals(got[0], __5)) alone++; else some++; int all = 0, lower = 0; bool found = false; bool flying = __5.Flying; int id = __5.thingIDNumber;
                for (int i = 0; i < k; i++)
                {
                    var p = got[i]; if (p.GetPosture() != PawnPosture.Standing || p.Flying != flying) continue;
                    if (p.Position != __0) { if (!p.pather.MovingNow || p.pather.nextCell != p.pather.Destination.Cell || p.pather.Destination.Cell != __0) continue; } else if (p.pather.MovingNow) continue;
                    if (ReferenceEquals(p, __5)) found = true; all++; if (p.thingIDNumber < id) lower++;
                }
                __2 = all; __3 = lower; __4 = found; if (Check) { compared++; Standing0.Call(__0, __1, out int a, out int b, out bool c, __5); if (a != all || b != lower || c != found) { if (wrong++ == 0) Log.Warning($"[Gone to Plaid] People standing at {__0} for {__5}: {all}, {lower}, {found}; the game says {a}, {b}, {c}"); __2 = a; __3 = b; __4 = c; } } return false;
            }
        }
        [HarmonyPatch]
        static class Patch_Directly
        {
            static bool Prepare() => PlaidMod.Settings.speedPlaces; static MethodBase TargetMethod() => directly;
            static bool Prefix(Pawn __0, ref bool __result)
            {
                if (!Usable()) return true; var next = __0.pather.nextCell; var here = __0.Position; int k = PawnStates.Around(__0.Map, Math.Min(next.x, here.x) - 1, Math.Min(next.z, here.z) - 1, Math.Max(next.x, here.x) + 1, Math.Max(next.z, here.z) + 1, got); if (k < 0) { game++; return true; }
                asked++; if (k <= 1) alone++; else some++; __result = Free(__0, next, here, k); if (Check) { compared++; bool g = Directly0.Call(__0); if (g != __result) { if (wrong++ == 0) Log.Warning($"[Gone to Plaid] May {__0} go straight to {next}: {__result}, the game says {g}"); __result = g; } } return false;
            }
        }
        static bool Free(Pawn me, IntVec3 next, IntVec3 here, int k)
        {
            if (k == 0 || k == 1 && ReferenceEquals(got[0], me)) return true; bool flying = me.Flying;
            for (int i = 0; i < k; i++)
            {
                var p = got[i]; if (ReferenceEquals(p, me) || p.GetPosture() != PawnPosture.Standing || p.Flying != flying) continue; var at = p.Position;
                if (p.pather.MovingNow) { if ((at == next && PawnCollisionTweenerUtility.WillBeFasterOnNextCell(me, p) || p.pather.nextCell == next || at == here || p.pather.nextCell == here && PawnCollisionTweenerUtility.WillBeFasterOnNextCell(p, me)) && p.thingIDNumber < me.thingIDNumber) return false; }
                else if (at == here || at == next) return false;
            }
            return true;
        }
        public static string Report() => "people around a pawn: " + (!MapWork.Has(MapWork.Places) ? "the game's way" : others ? "the game's way, another mod changes them" : $"{asked:N0} times from the table of pawns, {alone:N0} with nobody there, {some:N0} with somebody; the game's way {game:N0} times") + (compared > 0 ? $"; compared {compared:N0}, wrong {wrong}" : "");
    }

    // Smoke, sparks, dust: the game works out for each of them a rotation in space, a matrix and a key, and looks the key up. Here those that can't
    // be seen are passed over, the key is looked up once per kind and picture, and turning and scaling are worked out for eight of them at once.
    public static unsafe class SmokeAtOnce
    {
        sealed class Kind { public FleckDef def; public int at; public bool plain, instanced; public Material mat; public Color color; public float w, h, y; public DrawBatch.BatchData data; }
        static Kind[] kinds = new Kind[0]; static int picture; static bool on, others; static int othersAt = -1; static float x0, z0, x1, z1, ex, ez; static Mesh plane;
        public static long drawn, hidden, game, compared, wrong; public static bool Check; public static void Zero() => drawn = hidden = game = compared = wrong = 0;
        static readonly float[] room = GC.AllocateArray<float>(8 * 8 + 16, true); static readonly float* S = (float*)(((long)Unsafe.AsPointer(ref room[0]) + 31) & ~31L); static readonly Matrix4x4[][] to = new Matrix4x4[8][]; static readonly int[] slot = new int[8]; static int waiting;

        internal static bool Begin()
        {
            picture++; waiting = 0; on = false; if (!MapWork.Has(MapWork.Smoke) || !PlaidMod.Settings.speedSmoke) return false;
            int f = Time.frameCount; if (othersAt < 0 || f - othersAt >= 600) { othersAt = f; others = Optimizations.OthersPatch(AccessTools.Method(typeof(FleckThrown), nameof(FleckThrown.Draw), new[] { typeof(DrawBatch) })) || Optimizations.OthersPatch(AccessTools.Method(typeof(FleckStatic), nameof(FleckStatic.Draw), new[] { typeof(DrawBatch) }), ModCompat.For.Moving) || Optimizations.OthersPatch(AccessTools.Method(typeof(FleckStatic), nameof(FleckStatic.Draw), new[] { typeof(float), typeof(DrawBatch) }), ModCompat.For.Moving) || Optimizations.OthersPatch(AccessTools.Method(typeof(Graphic_Fleck), nameof(Graphic_Fleck.DrawFleck))) || Optimizations.OthersPatch(AccessTools.PropertyGetter(typeof(FleckStatic), nameof(FleckStatic.Alpha))); }
            if (others || ModCompat.Tents(Find.CurrentMap)) return false; plane = MeshPool.plane10; var b = plane.bounds.extents; ex = b.x; ez = b.z; var v = View(); x0 = v.minX - 1f; z0 = v.minZ - 1f; x1 = v.maxX + 2f; z1 = v.maxZ + 2f; return on = true;
        }
        public static Func<CellRect> View = () => Find.CameraDriver.CurrentViewRect;
        static Kind Of(FleckDef d)
        {
            int i = d.index; if (i >= kinds.Length) Array.Resize(ref kinds, Math.Max(i + 64, 256)); var k = kinds[i]; if (k == null || !ReferenceEquals(k.def, d)) kinds[i] = k = new Kind { def = d }; if (k.at == picture) return k;
            k.at = picture; k.data = null; k.plain = false; var g = d.graphicData; if (g == null || !(g.Graphic is Graphic_Fleck f) || f.GetType() != typeof(Graphic_Fleck)) return k;
            k.mat = f.MatSingle; k.color = f.Color; k.w = f.data.drawSize.x; k.h = f.data.drawSize.y; k.instanced = f.data.renderInstanced; k.y = d.altitudeLayer.AltitudeFor(d.altitudeLayerIncOffset); k.plain = true; return k;
        }
        // false: this one is drawn the game's way
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool One(ref FleckStatic f, DrawBatch batch)
        {
            if (!on) return false; var d = f.def; var ks = kinds; int i = d.index; Kind k; if ((uint)i >= (uint)ks.Length || (k = ks[i]) == null || k.at != picture || !ReferenceEquals(k.def, d)) k = Of(d); if (!k.plain) { game++; return false; }
            ref var p = ref f.position; float px = p.worldPosition.x + p.unattachedDrawOffset.x + p.attachedOffset.x + 0f * p.height + p.anchorOffset.x, py = k.y + p.unattachedDrawOffset.y + p.attachedOffset.y + 0f * p.height + p.anchorOffset.y, pz = p.worldPosition.z + p.unattachedDrawOffset.z + p.attachedOffset.z + p.height + p.anchorOffset.z;
            float sx = f.linearScale.x * f.curvedScale.x * k.w, sy = f.linearScale.y * f.curvedScale.y, sz = f.linearScale.z * f.curvedScale.z * k.h; if (sx < 0f && sy >= 0f || sx >= 0f && sy < 0f) { game++; return false; }       // (drawn mirrored)
            float r = Math.Abs(sx) * ex + Math.Abs(sz) * ez; if (px + r < x0 || px - r > x1 || pz + r < z0 || pz - r > z1) { hidden++; return true; }
            float a = f.Alpha; if (a <= 0f) return true; var c = k.color * f.instanceColor; c.a *= a; drawn++;
            var data = k.data; if (data == null || data.ptr >= DrawBatch.MaxCountPerBatch) data = k.data = batch.GetBatchDataForInsertion(new DrawBatch.BatchKey(plane, k.mat, 0, k.instanced, null)); int at = data.ptr; data.ptr = at + 1; data.colors[at] = c; data.hasAnyColors = true;
            int w = waiting; float* s = S; s[w] = f.exactRotation; s[8 + w] = px; s[16 + w] = py; s[24 + w] = pz; s[32 + w] = sx; s[40 + w] = sy; s[48 + w] = sz; to[w] = data.matrices; slot[w] = at; if (++w == 8) { waiting = 8; Turn(); } else waiting = w; return true;
        }
        internal static void End() { if (waiting > 0) Turn(); if (on) Array.Clear(to); on = false; }
        static void Turn()
        {
            float* s = S; int n = waiting; waiting = 0; var half = Vector256.Load(s) * Vector256.Create(0.017453292f) * Vector256.Create(0.5f); var (sin, cos) = Vector256.SinCos(half); var twice = sin + sin; var c = Vector256<float>.One - sin * twice; var d = cos * twice;
            float* o = stackalloc float[32]; var sx = Vector256.Load(s + 32); var sz = Vector256.Load(s + 48); Vector256.Store(c * sx, o); Vector256.Store(-(d * sx), o + 8); Vector256.Store(d * sz, o + 16); Vector256.Store(c * sz, o + 24);
            for (int i = 0; i < n; i++)
            {
                ref var m = ref to[i][slot[i]]; m.m00 = o[i]; m.m10 = 0f; m.m20 = o[8 + i]; m.m30 = 0f; m.m01 = 0f; m.m11 = s[40 + i]; m.m21 = 0f; m.m31 = 0f; m.m02 = o[16 + i]; m.m12 = 0f; m.m22 = o[24 + i]; m.m32 = 0f; m.m03 = s[8 + i]; m.m13 = s[16 + i]; m.m23 = s[24 + i]; m.m33 = 1f;
                if (Check) { compared++; var g = Matrix4x4.TRS(new Vector3(s[8 + i], s[16 + i], s[24 + i]), Quaternion.AngleAxis(s[i], Vector3.up), new Vector3(s[32 + i], s[40 + i], s[48 + i])); float worst = 0f; for (int k = 0; k < 16; k++) worst = Math.Max(worst, Math.Abs(g[k] - m[k])); if (worst > 1e-4f * Math.Max(1f, Math.Max(Math.Abs(s[32 + i]), Math.Abs(s[48 + i])))) wrong++; }
            }
        }
        [HarmonyPatch(typeof(FleckManager), nameof(FleckManager.FleckManagerDraw))]
        static class Patch
        {
            static bool Prepare() => PlaidMod.Settings.speedSmoke && PlaidMod.Settings.speedFleckDraw;
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code) => Crowd.Replace(code, "smoke and sparks", (AccessTools.Method(typeof(DrawBatch), nameof(DrawBatch.Flush)), new[] { new CodeInstruction(System.Reflection.Emit.OpCodes.Call, AccessTools.Method(typeof(SmokeAtOnce), nameof(Flush))) }));
            static void Prefix() => Begin(); static void Finalizer() { waiting = 0; on = false; }
        }
        static void Flush(DrawBatch b, bool draw) { End(); b.Flush(draw); }
        public static string Report() => "smoke, sparks, dust: " + (!MapWork.Has(MapWork.Smoke) ? "one at a time" : others ? "one at a time, another mod changes them" : $"{drawn:N0} turned and scaled eight at a time, {hidden:N0} out of view passed over, {game:N0} the game's way") + (compared > 0 ? $"; compared {compared:N0}, wrong {wrong}" : "");
    }

    // Glass, smoke, shadows ...: what lies further from the camera has to be drawn first. The engine works out how far everything is, sorts, and numbers the
    // distances. They are rounded to 1/4096 of a tile, so here each one is a bit in a row of bits; counting the bits above gives the same numbers without sorting.
    public static unsafe class DepthBits
    {
        static readonly Type type = Named.Type("RimWorldWaylith.Rendering.TransparentDepthOrder"); const int Most = 1 << 21; static ulong[] bits; static int[] above; static int[] who = new int[4096]; static int[] how = new int[4096];
        public static long times, commands, ranked, game, compared, wrong; public static bool Check; static bool again; public static void Zero() => times = commands = ranked = game = compared = wrong = 0;
        static MethodInfo Target => type == null ? null : AccessTools.DeclaredMethod(type, "Compute");
        [HarmonyPatch]
        static class Patch
        {
            static bool Prepare() => PlaidMod.Settings.speedDepth && Target != null; static MethodBase TargetMethod() => Target;
            static bool Prefix(object __instance, Waylith.Rendering.MeshDrawCommand[] __0, int __1, ref Matrix __2, ref ushort[] ___ranks, ref float[] ___sortKeys, ref int[] ___sortIndices)
            {
                if (again || !MapWork.Has(MapWork.Depth)) return true; if (___ranks.Length < __1) { int n = Math.Max(__1, ___ranks.Length * 2); ___ranks = new ushort[n]; ___sortKeys = new float[n]; ___sortIndices = new int[n]; }
                if (!Rank(__0, __1, ref __2, ___ranks)) { game++; return true; } times++; commands += __1;
                if (Check) { compared++; var mine = ___ranks.AsSpan(0, __1).ToArray(); again = true; try { Target.Invoke(__instance, new object[] { __0, __1, __2 }); } finally { again = false; } if (!mine.AsSpan().SequenceEqual(___ranks.AsSpan(0, __1))) wrong++; } return false;
            }
        }
        // false: too far away or too many different distances, the engine sorts them
        public static bool Rank(Waylith.Rendering.MeshDrawCommand[] cs, int count, ref Matrix view, ushort[] ranks)
        {
            bits ??= new ulong[Most >> 6]; above ??= new int[(Most >> 6) + 1]; if (who.Length < count) { who = new int[count * 2]; how = new int[count * 2]; } int n = 0, low = int.MaxValue, high = -1; float a = view.M31, b = view.M32, c = view.M33, d = view.M34; bool fits = true; Waylith.Rendering.Material last = null; int queue = 0;
            Array.Clear(ranks, 0, count); fixed (ulong* bit = bits)
            {
                for (int i = 0; i < count; i++)
                {
                    ref var m = ref cs[i]; int q = m.RenderQueueOverride; if (q <= 0) { var mat = m.Material; if (!ReferenceEquals(mat, last)) { queue = mat.RenderQueue; last = mat; } q = queue; } if (q <= 2500) continue;
                    float x, y, z; if (m.Instancing is { } many && many.SortCentre is { } centre) { x = centre.X; y = centre.Y; z = centre.Z; }
                    else
                    {
                        Middle(m.Mesh, m.SubmeshIndex, out float mx, out float my, out float mz); var t = m.Matrix; x = t.M11 * mx + t.M12 * my + t.M13 * mz + t.M14; y = t.M21 * mx + t.M22 * my + t.M23 * mz + t.M24; z = t.M31 * mx + t.M32 * my + t.M33 * mz + t.M34;
                    }
                    float far = Math.Abs(a * x + b * y + c * z + d); if (!float.IsFinite(far)) continue; far = MathF.Round(far * 4096f); if (!(far < Most)) { fits = false; break; }
                    int k = (int)far; bit[k >> 6] |= 1UL << (k & 63); if (k < low) low = k; if (k > high) high = k; who[n] = i; how[n++] = k;
                }
                if (n > 0)
                {
                    int from = low >> 6, end = high >> 6, sum = 0; if (fits) { for (int w = end; w >= from; w--) { above[w] = sum; sum += System.Numerics.BitOperations.PopCount(bit[w]); } if (sum > 65535) fits = false; }
                    if (fits) for (int i = 0; i < n; i++) { int k = how[i]; ranks[who[i]] = (ushort)(above[k >> 6] + System.Numerics.BitOperations.PopCount(bit[k >> 6] & (ulong.MaxValue << (k & 63)) << 1)); }
                    new Span<ulong>(bit + from, end - from + 1).Clear(); ranked += n;
                }
            }
            return fits;
        }
        // the middle of what is drawn, as the engine takes it: a piece of a bigger shape counts from its lowest point
        static void Middle(Waylith.Graphics.Meshes.Mesh mesh, int sub, out float x, out float y, out float z)
        {
            var cpu = mesh.CpuStorage; var parts = cpu.SubMeshes; var all = cpu.Bounds; if ((uint)sub < (uint)parts.Length)
            {
                ref readonly var p = ref parts[sub].Bounds; if (!(p.MinX > p.MaxX || p.MinY > p.MaxY || p.MinZ > p.MaxZ) && !(p.MinX == 0f && p.MinY == 0f && p.MinZ == 0f && p.MaxX == 0f && p.MaxY == 0f && p.MaxZ == 0f))
                { x = (p.MinX + p.MaxX) * 0.5f; z = (p.MinZ + p.MaxZ) * 0.5f; y = all.MinY != p.MinY || all.MaxY != p.MaxY ? p.MinY : (p.MinY + p.MaxY) * 0.5f; return; }
            }
            x = (all.MinX + all.MaxX) * 0.5f; y = (all.MinY + all.MaxY) * 0.5f; z = (all.MinZ + all.MaxZ) * 0.5f;
        }
        public static string Report() => "what lies on top of what: " + (!MapWork.Has(MapWork.Depth) ? "the engine's way" : $"{times:N0} times {(times == 0 ? 0 : commands / times):N0} commands, numbered by counting bits; the engine's way {game:N0} times") + (compared > 0 ? $"; compared {compared:N0}, wrong {wrong}" : "");
    }
}
