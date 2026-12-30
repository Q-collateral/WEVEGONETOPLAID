using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using HarmonyLib;
using RimWorld;
using Verse;
using Waylith.Rendering;

namespace GoneToPlaid
{
    // No change, no work: what was sent to be drawn for a square of the map is kept and sent again as one block.
    // For every picture the game goes through all squares of the map (3,481 on a 1000 x 1000 map), asks each whether it reaches into the view, and
    // hands over the draw commands of those that do one at a time: from the square to its layers, to their pieces, to the shape and the material, all
    // over the memory. About 1,560 of the 2,000 commands of a colony's picture come from there, and nearly all are the same as in the picture before.
    //  - Where to look: the two corners of the view say which squares to look at, a little wider by as much as anything on this map hangs over its
    //    square, and by the length of the shadows.
    //  - What is kept: the commands of a square, side by side, until one of its layers is made anew. Layers that decide for each picture (water, gas,
    //    zones, plans, power lines, sun shadows, darkness, all layers of other mods) are asked each time, at their place in between.
    //  - In two passes: first all squares are looked at, then the blocks are copied, and while one is copied the next is already on its way from memory.
    // The commands come out the same and in the same order as the game's.
    public static class KeptDraws
    {
        static readonly Type submission = Named.Type("Waylith.Rendering.MeshDrawSubmission"); static readonly FieldInfo commandsField = submission == null ? null : AccessTools.Field(submission, "Commands");
        static readonly AccessTools.FieldRef<MapDrawer, Section[,]> Sections = AccessTools.FieldRefAccess<MapDrawer, Section[,]>("sections"); static readonly AccessTools.FieldRef<MapDrawer, Map> MapOf = AccessTools.FieldRefAccess<MapDrawer, Map>("map"); static readonly AccessTools.FieldRef<MapDrawer, List<MapDrawLayer>> Global = AccessTools.FieldRefAccess<MapDrawer, List<MapDrawLayer>>("global");
        static readonly AccessTools.FieldRef<Section, List<SectionLayer>> Layers = AccessTools.FieldRefAccess<Section, List<SectionLayer>>("layers"); static readonly AccessTools.FieldRef<Section, bool> AnyDirty = AccessTools.FieldRefAccess<Section, bool>("anyLayerDirty"); static readonly AccessTools.FieldRef<Section, CellRect> Bounds = AccessTools.FieldRefAccess<Section, CellRect>("bounds");
        static readonly AccessTools.FieldRef<SectionLayer, Section> SectionOf = AccessTools.FieldRefAccess<SectionLayer, Section>("section");
        static readonly Func<MapDrawer, CellRect> View = AccessTools.MethodDelegate<Func<MapDrawer, CellRect>>(AccessTools.PropertyGetter(typeof(MapDrawer), "ViewRect")); static readonly Func<Map, CellRect, CellRect> SunView = AccessTools.MethodDelegate<Func<Map, CellRect, CellRect>>(AccessTools.Method(Named.Type("Verse.SectionLayer_SunShadows"), "GetSunShadowsViewRect"));
        static AccessTools.FieldRef<bool> scoped; static AccessTools.FieldRef<object> capturing; static AccessTools.FieldRef<long> nextOrder, nextSequence; static System.Threading.Lock root;

        // ---------------- the engine's list ----------------
        abstract class Store { public abstract int Count { get; } public abstract Array Room(int n); public abstract void Keep(int from, int n, Array to, int at); public abstract void Send(Array a, int from, int n); public abstract void Near(Array a, int n); public abstract bool Same(Array a, int at, int from, int n); }
        sealed class Store<T> : Store where T : struct
        {
            readonly List<T> l; readonly nint order, sequence, command; readonly int commandSize;
            public Store() { l = (List<T>)commandsField.GetValue(null); FieldInfo F(string n) => AccessTools.Field(typeof(T), "<" + n + ">k__BackingField"); order = DrawCopies.Offset(typeof(T), F("Order")); sequence = DrawCopies.Offset(typeof(T), F("Sequence")); command = DrawCopies.Offset(typeof(T), F("Command")); if (F("Order").FieldType != typeof(long) || F("Sequence").FieldType != typeof(long) || F("Command").FieldType != typeof(MeshDrawCommand)) throw new Exception("the engine's draw list looks different than expected"); }
            static ref TField At<TField>(ref T x, nint offset) => ref Unsafe.As<byte, TField>(ref Unsafe.AddByteOffset(ref Unsafe.As<T, byte>(ref x), offset));
            public override int Count => l.Count; public override Array Room(int n) => new T[n];
            public override void Keep(int from, int n, Array to, int at) => CollectionsMarshal.AsSpan(l).Slice(from, n).CopyTo(((T[])to).AsSpan(at, n));
            public override void Send(Array a, int from, int n)
            {
                using (root.EnterScope())
                {
                    int c = l.Count; CollectionsMarshal.SetCount(l, c + n); var to = CollectionsMarshal.AsSpan(l).Slice(c, n); ((T[])a).AsSpan(from, n).CopyTo(to);
                    long o = nextOrder(), q = nextSequence(); for (int i = 0; i < to.Length; i++) { At<long>(ref to[i], order) = o++; At<long>(ref to[i], sequence) = q++; } nextOrder() = o; nextSequence() = q;
                }
            }
            public override unsafe void Near(Array a, int n) { if (!Sse.IsSupported) return; ref byte b = ref Unsafe.As<T, byte>(ref MemoryMarshal.GetArrayDataReference((T[])a)); fixed (byte* p = &b) for (int i = 0, e = Math.Min(n * Unsafe.SizeOf<T>(), 4096); i < e; i += 64) Sse.Prefetch0(p + i); }
            // (benchmark) are the commands in the list the same as those kept?
            public override bool Same(Array a, int at, int from, int n)
            {
                var x = ((T[])a).AsSpan(at, n); var y = CollectionsMarshal.AsSpan(l).Slice(from, n); for (int i = 0; i < n; i++) { ref var p = ref At<MeshDrawCommand>(ref x[i], command); ref var q = ref At<MeshDrawCommand>(ref y[i], command); if (!ReferenceEquals(p.Mesh, q.Mesh) || !ReferenceEquals(p.Material, q.Material) || p.Matrix != q.Matrix || p.SubmeshIndex != q.SubmeshIndex || p.PassId != q.PassId || p.Layer != q.Layer || p.RenderQueueOverride != q.RenderQueueOverride || p.Instancing != q.Instancing || p.Storage != q.Storage || !p.PropertyRange.IsEmpty || !q.PropertyRange.IsEmpty) return false; } return true;
            }
        }
        static Store store; static bool tried; public static string problem = "";
        static bool Ready()
        {
            if (tried) return store != null; tried = true; try
            {
                if (commandsField == null) throw new Exception("no draw list"); scoped = AccessTools.StaticFieldRefAccess<bool>(AccessTools.Field(submission, "HasScopedOrder")); capturing = Obj(AccessTools.Field(submission, "captureTarget")); nextOrder = AccessTools.StaticFieldRefAccess<long>(AccessTools.Field(submission, "nextSubmissionOrder")); nextSequence = AccessTools.StaticFieldRefAccess<long>(AccessTools.Field(submission, "nextSubmissionSequence")); root = (System.Threading.Lock)AccessTools.Field(submission, "SyncRoot").GetValue(null);
                store = (Store)Activator.CreateInstance(typeof(Store<>).MakeGenericType(commandsField.FieldType.GetGenericArguments()[0]));
            }
            catch (Exception e) { problem = (e.InnerException ?? e).Message; Log.Message("[Gone to Plaid] The map's draw commands aren't kept: " + problem); }
            return store != null;
        }
        static AccessTools.FieldRef<object> Obj(FieldInfo f) { var d = new DynamicMethod("at_" + f.Name, typeof(object).MakeByRefType(), Type.EmptyTypes, typeof(KeptDraws).Module, true); var g = d.GetILGenerator(); g.Emit(OpCodes.Ldsflda, f); g.Emit(OpCodes.Ret); return (AccessTools.FieldRef<object>)d.CreateDelegate(typeof(AccessTools.FieldRef<object>)); }

        // ---------------- which layers may be kept ----------------
        // the game's own layers whose commands only change when they are made anew, or with one of the switches in Switches()
        static readonly HashSet<string> steady = new HashSet<string> { "MapDrawLayer", "SectionLayer_Terrain", "SectionLayer_TerrainScatter", "SectionLayer_TerrainEdges", "SectionLayer_BridgeProps", "SectionLayer_SubstructureProps", "SectionLayer_GravshipHull", "SectionLayer_Snow", "SectionLayer_Sand", "SectionLayer_FogOfWar", "SectionLayer_LightingOverlay", "SectionLayer_IndoorMask", "SectionLayer_EdgeShadows" };
        static readonly Dictionary<Type, bool> kinds = new Dictionary<Type, bool>();
        static bool Patched(MethodBase m) { var i = m == null ? null : Harmony.GetPatchInfo(m); return i != null && i.Owners.Any(o => !MapPieces.Known.Contains(o)); }
        static bool Steady(SectionLayer l)
        {
            var t = l.GetType(); if (kinds.TryGetValue(t, out bool b)) return b; var game = typeof(Section).Assembly; var draw = AccessTools.Method(t, nameof(MapDrawLayer.DrawLayer), Type.EmptyTypes); var seen = AccessTools.PropertyGetter(t, nameof(MapDrawLayer.Visible));
            b = t.Assembly == game && draw != null && seen != null && (draw.DeclaringType == typeof(MapDrawLayer) || draw.DeclaringType == typeof(SectionLayer_Things)) && seen.DeclaringType.Assembly == game && steady.Contains(seen.DeclaringType.Name) && !Patched(draw) && !Patched(seen) && !Patched(AccessTools.Method(typeof(MapDrawLayer), nameof(MapDrawLayer.DrawLayer), Type.EmptyTypes)); return kinds[t] = b;
        }
        static int Switches() => (DebugViewSettings.drawTerrain ? 1 : 0) | (DebugViewSettings.drawShadows ? 2 : 0) | (DebugViewSettings.drawFog ? 4 : 0) | (DebugViewSettings.drawLightingOverlay ? 8 : 0) | (DebugViewSettings.drawSand ? 16 : 0) | (DebugViewSettings.drawSnow ? 32 : 0) | (DebugViewSettings.drawThingsPrinted ? 64 : 0) | (WorldComponent_GravshipController.CutsceneInProgress ? 128 : 0);

        // ---------------- the squares ----------------
        sealed class Block { public int made, switches, used, n; public Array a; public int[] from, count; public SectionLayer[] ask; }      // ask[i]: a layer asked each time; null: a stretch of kept commands
        sealed class Of { public Section[,] s; public int nx, nz, over, kept; public bool plain; public Block[] block; public int[] made; public bool[] noted; public readonly List<int> changed = new List<int>(); public readonly HashSet<int> far = new HashSet<int>(); }
        static readonly ConditionalWeakTable<MapDrawer, Of> all = new ConditionalWeakTable<MapDrawer, Of>(); static MapDrawer lastD; static Of last;
        public static long pictures, looked, sent, made, asked, compared, wrong; public static bool Check; static int now; static string firstWrong = ""; public static void Zero() { pictures = looked = sent = made = asked = compared = wrong = 0; firstWrong = ""; }
        static int Hangs(Section s) { var b = Bounds(s); var c = s.CellRect; return Math.Max(0, Math.Max(Math.Max(c.minX - b.minX, b.maxX - c.maxX), Math.Max(c.minZ - b.minZ, b.maxZ - c.maxZ))); }
        static Of Get(MapDrawer d)
        {
            var s = Sections(d); if (s == null) return null; if (ReferenceEquals(d, lastD) && last.s == s) return last; if (all.TryGetValue(d, out var o) && o.s == s) { lastD = d; return last = o; } if (o != null) all.Remove(d);
            int nx = s.GetLength(0), nz = s.GetLength(1); o = new Of { s = s, nx = nx, nz = nz, block = new Block[nx * nz], made = new int[nx * nz], noted = new bool[nx * nz], plain = true };
            bool one = false; foreach (var x in s) { if (x == null) return null; if (MapPieces.Bare(x)) { if (one) continue; one = true; MapPieces.Layers(x); } int hang = Hangs(x); if (hang > FarOver) o.far.Add(x.botLeft.x / Section.Size * nz + x.botLeft.z / Section.Size); else o.over = Math.Max(o.over, hang); foreach (var l in Layers(x)) if (l is SectionLayer_Dynamic && !(l.GetType().Name is "SectionLayer_SunShadows" or "SectionLayer_EdgeShadows" && l.GetType().Assembly == typeof(Section).Assembly)) o.plain = false; }
            all.Add(d, o); lastD = d; return last = o;
        }
        // a layer of this square was made anew (or given back)
        internal static void Changed(Section s)
        {
            var d = s?.map?.mapDrawer; if (d == null || !all.TryGetValue(d, out var o)) return; int x = s.botLeft.x / Section.Size, z = s.botLeft.z / Section.Size; if ((uint)x >= (uint)o.nx || (uint)z >= (uint)o.nz || !ReferenceEquals(o.s[x, z], s)) return; int i = x * o.nz + z;
            System.Threading.Interlocked.Increment(ref o.made[i]); lock (o.changed) if (!o.noted[i]) { o.noted[i] = true; o.changed.Add(i); }
        }
        static void Changed(MapDrawLayer l) { if (l is SectionLayer s) Changed(SectionOf(s)); }

        static readonly List<int> work = new List<int>(); static readonly List<byte> how = new List<byte>();
        static bool Draw(MapDrawer d)
        {
            if (scoped() || capturing() != null || DebugViewSettings.drawSectionEdges || WorldComponent_GravshipController.GravshipRenderInProgess || !Crowd.OnMain) return false; var o = Get(d); if (o == null || !o.plain) return false; var map = MapOf(d); now++; pictures++;
            lock (o.changed) { foreach (int i in o.changed) { o.noted[i] = false; Hang(o, i); } o.changed.Clear(); } foreach (int i in o.far) o.over = Math.Max(o.over, Hangs(o.s[i / o.nz, i % o.nz]));
            var view = View(d); foreach (var l in Global(d)) if (l.Visible) { if (l.Dirty) { l.Regenerate(); l.RefreshSubMeshBounds(); } l.DrawLayer(); }
            var sun = SunView(map, view); int S = Section.Size, x0 = Math.Max(0, Math.Min(view.minX - o.over, sun.minX)) / S, x1 = Math.Min(o.nx - 1, Math.Max(view.maxX + o.over, sun.maxX) / S), z0 = Math.Max(0, Math.Min(view.minZ - o.over, sun.minZ)) / S, z1 = Math.Min(o.nz - 1, Math.Max(view.maxZ + o.over, sun.maxZ) / S); int sw = Switches();
            // first pass: what is to be done with each square (1: send its block, 2: the game's way, and keep it, 3: something in it is to be made first, 0: only shadows reaching into the view)
            work.Clear(); how.Clear(); for (int x = x0; x <= x1; x++) for (int z = z0; z <= z1; z++) { var s = o.s[x, z]; int i = x * o.nz + z; work.Add(i); if (!view.Overlaps(Bounds(s))) { how.Add(0); continue; } if (AnyDirty(s)) { how.Add(3); continue; } var b = o.block[i]; how.Add(b != null && b.made == o.made[i] && b.switches == sw ? (byte)1 : (byte)2); } looked += work.Count;
            // second pass
            for (int k = 0; k < work.Count; k++)
            {
                int i = work[k]; var s = o.s[i / o.nz, i % o.nz]; if (k + 1 < work.Count && how[k + 1] == 1) { var next = o.block[work[k + 1]]; if (next.n > 0) store.Near(next.a, next.n); }
                switch (how[k]) { case 0: s.DrawDynamicSections(view); break; case 1: Send(o.block[i], s); break; case 2: if (o.block[i] == null) o.kept++; o.block[i] = Make(s, o.made[i], sw); break; default: s.DrawSection(); break; }
            }
            if (o.kept > 400 && now % 600 == 0) for (int i = 0; i < o.block.Length; i++) if (o.block[i] != null && now - o.block[i].used > 600) { o.block[i] = null; o.kept--; }
            return true;
        }
        // ---------------- only the squares near the view ----------------
        // The game asks every square of the map in every picture whether its shadows reach into the view: 94,000 squares on a map of 1300 x 1300 with 16 floors, 10 ms. What a square draws and what its shadows need to be drawn
        // depends on where it lies, so the squares that come into question are known without asking. In their order each is drawn by the game's own code. This is for maps whose drawing other mods change too (the pieces above stay out of the way there).
        static string nearProblem = ""; static int nearLook; static bool nearOk; public static long nearPictures, nearSquares; public static bool NearOff; static readonly List<int> near = new List<int>();
        static bool Alone(MethodBase m) { var i = m == null ? null : Harmony.GetPatchInfo(m); if (m == null) return false; if (i == null) return true; foreach (var p in i.Transpilers) if (!Optimizations.IsMine(p.owner)) return false; foreach (var p in i.Prefixes) if (!Optimizations.IsMine(p.owner) && p.PatchMethod.ReturnType == typeof(bool)) return false; return true; }
        static bool Untouched(MethodBase m) { var i = m == null ? null : Harmony.GetPatchInfo(m); return m != null && (i == null || i.Owners.All(Optimizations.IsMine)); }
        static bool Nearby(MapDrawer d)
        {
            if (NearOff || WorldComponent_GravshipController.GravshipRenderInProgess || !Crowd.OnMain) return false; var o = Get(d); if (o == null || !o.plain) return false;
            if (nearLook-- <= 0) { nearLook = 3000; nearOk = Alone(AccessTools.Method(typeof(MapDrawer), nameof(MapDrawer.DrawMapMesh))) && Alone(AccessTools.Method(typeof(Section), nameof(Section.DrawDynamicSections))) && Untouched(AccessTools.Method(typeof(Section).Assembly.GetType("Verse.SectionLayer_SunShadows") ?? typeof(Section).Assembly.GetType("RimWorld.SectionLayer_SunShadows"), "ShouldDrawDynamic")) && Untouched(AccessTools.Method(typeof(Section).Assembly.GetType("Verse.SectionLayer_EdgeShadows") ?? typeof(Section).Assembly.GetType("RimWorld.SectionLayer_EdgeShadows"), "ShouldDrawDynamic")); } if (!nearOk) return false;
            lock (o.changed) { foreach (int i in o.changed) { o.noted[i] = false; Hang(o, i); } o.changed.Clear(); }
            var map = MapOf(d); var view = View(d); foreach (var l in Global(d)) if (l.Visible) { if (l.Dirty) { l.Regenerate(); l.RefreshSubMeshBounds(); } l.DrawLayer(); }
            var sun = SunView(map, view); int S = Section.Size, x0 = Math.Max(0, Math.Min(view.minX - o.over, sun.minX)) / S, x1 = Math.Min(o.nx - 1, Math.Max(view.maxX + o.over, sun.maxX) / S), z0 = Math.Max(0, Math.Min(view.minZ - o.over, sun.minZ)) / S, z1 = Math.Min(o.nz - 1, Math.Max(view.maxZ + o.over, sun.maxZ) / S);
            near.Clear(); for (int x = x0; x <= x1; x++) for (int z = z0; z <= z1; z++) near.Add(x * o.nz + z); if (o.far.Count > 0) { int n = near.Count; foreach (int i in o.far) { int x = i / o.nz, z = i % o.nz; if ((x < x0 || x > x1 || z < z0 || z > z1) && view.Overlaps(Bounds(o.s[x, z]))) near.Add(i); } if (near.Count > n) near.Sort(); }
            nearPictures++; nearSquares += near.Count; for (int k = 0; k < near.Count; k++) { int i = near[k]; var s = o.s[i / o.nz, i % o.nz]; if (view.Overlaps(Bounds(s))) s.DrawSection(); else s.DrawDynamicSections(view); } return true;
        }
        // how far the things of a square hang over its edge. A square that was never made has no real place yet: these are few or many, but each is looked at by itself
        const int FarOver = 64; static void Hang(Of o, int i) { int h = Hangs(o.s[i / o.nz, i % o.nz]); if (h > FarOver) o.far.Add(i); else { o.over = Math.Max(o.over, h); if (o.far.Count > 0) o.far.Remove(i); } }
        static readonly List<(int from, int n, SectionLayer ask)> parts = new List<(int, int, SectionLayer)>();
        static Block Make(Section s, int version, int sw)
        {
            parts.Clear(); int n = 0; foreach (var l in Layers(s))
            {
                if (!Steady(l)) { l.DrawLayer(); parts.Add((0, 0, l)); continue; } int c = store.Count; l.DrawLayer(); int m = store.Count - c; if (m <= 0) continue; n += m;
                if (parts.Count > 0 && parts[parts.Count - 1] is var p && p.ask == null && p.from + p.n == c) parts[parts.Count - 1] = (p.from, p.n + m, null); else parts.Add((c, m, null));
            }
            var b = new Block { made = version, switches = sw, used = now, n = n, a = store.Room(n), from = new int[parts.Count], count = new int[parts.Count], ask = new SectionLayer[parts.Count] }; int at = 0;
            for (int i = 0; i < parts.Count; i++) { var p = parts[i]; b.ask[i] = p.ask; if (p.ask != null) continue; store.Keep(p.from, p.n, b.a, at); b.from[i] = at; b.count[i] = p.n; at += p.n; } made++; return b;
        }
        static void Send(Block b, Section s)
        {
            b.used = now; if (Check) Compare(b, s); for (int i = 0; i < b.ask.Length; i++) { var l = b.ask[i]; if (l != null) { l.DrawLayer(); asked++; } else store.Send(b.a, b.from[i], b.count[i]); } sent += b.n;
        }
        // (benchmark) the kept commands against those the game would send now; they are sent aside, nothing of it is drawn
        static readonly List<MeshDrawCommand> aside = new List<MeshDrawCommand>();
        static void Compare(Block b, Section s)
        {
            compared++; aside.Clear(); using (MeshDrawSubmission.BeginCapture(aside)) foreach (var l in Layers(s)) if (Steady(l)) l.DrawLayer(); var kept = Commands(b); bool same = kept.Count == aside.Count; for (int i = 0; same && i < kept.Count; i++) { var p = kept[i]; var q = aside[i]; same = ReferenceEquals(p.Mesh, q.Mesh) && ReferenceEquals(p.Material, q.Material) && p.Matrix == q.Matrix && p.SubmeshIndex == q.SubmeshIndex && p.PassId == q.PassId && p.Layer == q.Layer && p.RenderQueueOverride == q.RenderQueueOverride; }
            if (!same && wrong++ == 0) firstWrong = $", first at {s.botLeft}: {kept.Count} kept, {aside.Count} now"; aside.Clear();
        }
        static readonly List<MeshDrawCommand> look = new List<MeshDrawCommand>(); static MethodInfo read;
        static List<MeshDrawCommand> Commands(Block b) { look.Clear(); if (b.n == 0) return look; read ??= AccessTools.PropertyGetter(b.a.GetType().GetElementType(), "Command"); foreach (var x in b.a) look.Add((MeshDrawCommand)read.Invoke(x, null)); return look; }

        static bool Mine => PlaidMod.Settings.speedKeptDraws && Ready();
        [HarmonyPatch(typeof(MapDrawer), nameof(MapDrawer.DrawMapMesh))]
        static class Patch_Draw
        {
            static bool Prepare() => Mine;
            static bool Prefix(MapDrawer __instance)
            {
                if (!MapWork.Has(MapWork.Blocks) && !ModCompat.Small(MapOf(__instance))) { if (nearProblem != "") return true; try { return !Nearby(__instance); } catch (Exception e) { nearProblem = e.Message; Log.Warning("[Gone to Plaid] Only the map's squares near the view: off, the game looks at all of them. " + e); return true; } }
                if (!MapWork.Has(MapWork.Blocks) || problem != "" || ModCompat.Small(MapOf(__instance))) return true; try { return !Draw(__instance); } catch (Exception e) { problem = e.Message; MapWork.Fail("the map's kept draw commands", e); return false; }
            }
        }
        // everything that makes a layer anew
        static void Anew(MapDrawLayer l) { try { l.Regenerate(); } finally { Changed(l); } }
        [HarmonyPatch]
        static class Patch_Anew
        {
            static bool Prepare() => Mine;
            static IEnumerable<MethodBase> TargetMethods() { foreach (var n in new[] { nameof(Section.TryUpdate), "RegenerateDirtyLayers", nameof(Section.RegenerateSingleLayer), nameof(Section.RegenerateAllLayers) }) yield return AccessTools.Method(typeof(Section), n); }
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code) => Crowd.Replace(code, "making a square's layer anew", (AccessTools.Method(typeof(MapDrawLayer), nameof(MapDrawLayer.Regenerate)), new[] { new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(KeptDraws), nameof(Anew))) }));
        }
        // and whoever else empties or fills one
        [HarmonyPatch]
        static class Patch_Pieces
        {
            static bool Prepare() => Mine; static IEnumerable<MethodBase> TargetMethods() { yield return AccessTools.Method(typeof(MapDrawLayer), "ClearSubMeshes"); yield return AccessTools.Method(typeof(MapDrawLayer), "FinalizeMesh"); yield return AccessTools.Method(typeof(MapDrawLayer), nameof(MapDrawLayer.Dispose), Type.EmptyTypes); }
            static void Postfix(MapDrawLayer __instance) => Changed(__instance);
        }
        public static string Report() => $"map squares sent: {(problem != "" ? "PROBLEM " + problem : !MapWork.Has(MapWork.Blocks) ? "the game's way" : pictures == 0 ? "never" : $"{pictures:N0} pictures, {looked / (double)pictures:0} squares looked at in each, {sent / (double)pictures:N0} commands sent again as they were, {made:N0} squares kept anew, {asked / (double)pictures:0} layers asked; furthest anything hangs over its square {last?.over} tiles")}" + (compared > 0 ? $"; compared {compared:N0}, wrong {wrong}{firstWrong}" : "");
    }

    // The engine's lookup. For every command of every picture it searches a table for the shape and two for the material, and checks that what it
    // finds is still right. Here the last picture's answer is looked at first: the command at the same place in the list is nearly always the same,
    // so its shape is known and only checked to be still the same on the graphics card. A material is looked up once for each picture, not once
    // for each command that uses it; while the list is gone through nothing else runs that could change one.
    public static class KeptLookups
    {
        delegate bool ShapeOf(DrawItemFactory f, Waylith.Graphics.Meshes.Mesh m, int sub, bool describe, out MeshDrawGeometry g, out string why); delegate bool BindOf(object cache, Material m, string key, out MaterialBinding b); delegate bool StillOf(MeshDrawGeometry g, Waylith.Graphics.Meshes.GpuMeshResource r);
        static ShapeOf shapeOf; static BindOf bindOf; static StillOf still; static readonly MethodInfo shape = AccessTools.Method(typeof(DrawItemFactory), "TryResolveMesh"), bind = AccessTools.Method(Named.Type("Waylith.Rendering.MaterialBindingCache"), "TryGetOrCreate");
        static bool active; static int batch; static string batchKey; static Waylith.Graphics.Meshes.Mesh[] shapes = new Waylith.Graphics.Meshes.Mesh[0]; static int[] subs = new int[0], slotAt = new int[0]; static MeshDrawGeometry[] found = new MeshDrawGeometry[0]; static Material[] mats = new Material[0];
        static readonly Dictionary<Material, int> slots = new Dictionary<Material, int>(ReferenceEqualityComparer.Instance as IEqualityComparer<Material>); static MaterialBinding[] slotBind = new MaterialBinding[256]; static int[] slotBatch = new int[256];
        public static long asked, shapesKept, bindsKept, compared, wrong; public static bool Check; public static void Zero() { asked = shapesKept = bindsKept = compared = wrong = 0; }
        static bool Ready()
        {
            try
            {
                shapeOf ??= (ShapeOf)Delegate.CreateDelegate(typeof(ShapeOf), shape); still ??= (StillOf)Delegate.CreateDelegate(typeof(StillOf), AccessTools.Method(typeof(DrawItemFactory), "ReferencesCurrentBuffers"));
                if (bindOf == null) { var d = new DynamicMethod("bind", typeof(bool), new[] { typeof(object), typeof(Material), typeof(string), typeof(MaterialBinding).MakeByRefType() }, typeof(KeptLookups).Module, true); var g = d.GetILGenerator(); g.Emit(OpCodes.Ldarg_0); g.Emit(OpCodes.Castclass, bind.DeclaringType); g.Emit(OpCodes.Ldarg_1); g.Emit(OpCodes.Ldarg_2); g.Emit(OpCodes.Ldarg_3); g.Emit(OpCodes.Callvirt, bind); g.Emit(OpCodes.Ret); bindOf = (BindOf)d.CreateDelegate(typeof(BindOf)); }
                return true;
            }
            catch (Exception e) { Log.Message("[Gone to Plaid] The engine's lookups are left as they are: " + e.Message); return false; }
        }
        public static void Forget() { slots.Clear(); Array.Clear(slotBind); Array.Clear(slotBatch); Array.Clear(mats); Array.Clear(shapes); Array.Clear(found); }
        static void Grow(int i) { int n = Math.Max(4096, i * 2); Array.Resize(ref shapes, n); Array.Resize(ref subs, n); Array.Resize(ref slotAt, n); Array.Resize(ref found, n); Array.Resize(ref mats, n); }
        static bool Shape(DrawItemFactory f, Waylith.Graphics.Meshes.Mesh m, int sub, bool describe, out MeshDrawGeometry g, out string why, int i)
        {
            if (!active || (uint)i > 1000000u) return shapeOf(f, m, sub, describe, out g, out why); if (i >= shapes.Length) Grow(i); asked++;
            if (ReferenceEquals(shapes[i], m) && subs[i] == sub && found[i] is { } old && m.GpuResource is { } r && still(old, r)) { shapesKept++; g = old; why = ""; if (Check) { compared++; if (!shapeOf(f, m, sub, describe, out var there, out _) || !ReferenceEquals(there, old)) wrong++; } return true; }
            bool ok = shapeOf(f, m, sub, describe, out g, out why); shapes[i] = m; subs[i] = sub; found[i] = ok ? g : null; return ok;
        }
        static bool Bind(object cache, Material m, string key, out MaterialBinding b, int i)
        {
            if (!active || (uint)i > 1000000u) return bindOf(cache, m, key, out b); if (i >= mats.Length) Grow(i); int s;
            if (ReferenceEquals(mats[i], m)) s = slotAt[i]; else { if (!slots.TryGetValue(m, out s)) { s = slots.Count; slots.Add(m, s); if (s >= slotBind.Length) { Array.Resize(ref slotBind, s * 2); Array.Resize(ref slotBatch, s * 2); } slotBatch[s] = 0; } mats[i] = m; slotAt[i] = s; }
            if (slotBatch[s] == batch && ReferenceEquals(batchKey, key)) { b = slotBind[s]; bindsKept++; if (Check) { compared++; int v = b.MaterialVersion; long gv = b.GlobalVersion; if (!bindOf(cache, m, key, out var there) || !ReferenceEquals(there, b) || there.MaterialVersion != v || there.GlobalVersion != gv) wrong++; } return true; }
            bool ok = bindOf(cache, m, key, out b); if (ok) { slotBind[s] = b; slotBatch[s] = batch; batchKey = key; } else slotBatch[s] = 0; return ok;
        }
        [HarmonyPatch(typeof(DrawItemFactory), nameof(DrawItemFactory.TryMake))]
        static class Patch_Make
        {
            static bool Prepare() => PlaidMod.Settings.speedKeptLookups && Ready();
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code, MethodBase __originalMethod)
            {
                int at = Array.FindIndex(__originalMethod.GetParameters(), p => p.Name == "queueOrder") + 1; if (at < 1) throw new Exception("the engine's lookup looks different than expected"); CodeInstruction[] To(string n) => new[] { new CodeInstruction(OpCodes.Ldarg_S, (byte)at), new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(KeptLookups), n)) };
                return Crowd.Replace(code, "the engine's lookup", (shape, To(nameof(Shape))), (bind, To(nameof(Bind))));
            }
        }
        // only the picture of the map; small pictures count from the start of a list of their own
        [HarmonyPatch]
        static class Patch_Picture
        {
            static MethodBase Target() { var t = Named.Type("RimWorldWaylith.Rendering.MapRenderFeature"); return t == null ? null : AccessTools.DeclaredMethod(t, "CaptureFrame"); }
            static bool Prepare() => PlaidMod.Settings.speedKeptLookups && Target() != null && Ready(); static MethodBase TargetMethod() => Target();
            static void Prefix() { if (!MapWork.Has(MapWork.Lookups)) return; active = true; if (++batch % 3000 == 0) Forget(); }
            static void Finalizer() => active = false;
        }
        public static string Report() => $"the engine's lookups: {(!MapWork.Has(MapWork.Lookups) ? "the engine's way" : asked == 0 ? "none" : $"{asked:N0} commands, shape known from the last picture {100.0 * shapesKept / asked:0.0}%, material known from the same picture {100.0 * bindsKept / asked:0.0}%")}" + (compared > 0 ? $"; compared {compared:N0}, wrong {wrong}" : "");
    }
}
