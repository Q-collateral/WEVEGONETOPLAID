using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using HarmonyLib;
using Verse;

namespace GoneToPlaid
{
    // Small pictures: portraits, and pawns drawn from a picture when zoomed out. For each one the engine writes the commands, hands them to the
    // graphics card and then stands still until the card has finished, before it goes on with the next. Nobody looks at the result until the frame
    // itself is drawn, and the card works through what it is handed in order, so there is nothing to wait for: here the next picture is prepared
    // while the card paints the last ones.
    //  - What the card still reads must not be written again. Each picture gets its own command buffer and its own "done" signal, and the room for
    //    numbers (positions, colours) comes in three sets; a set is only used again once every picture made with it is done.
    //  - Before a picture is read back, given up, or drawn into by the interface, all of them are waited for.
    // The commands, their order and what is painted are the engine's.
    public static class SmallPictures
    {
        const int Sets = 3, PerSet = 24, MostItems = 800;
        struct Slot { public CommandBuffer commands; public VkFence done; public bool pending; }
        static readonly Type baker = Named.Type("RimWorldWaylith.Rendering.CameraTextureBaker"), context = Named.Type("RimWorldWaylith.Rendering.OffscreenRenderContext"), encoder = Named.Type("Waylith.Rendering.VulkanMeshDrawEncoder");
        static AccessTools.FieldRef<object, CommandBuffer> commandsOf; static AccessTools.FieldRef<object, VkFence> fenceOf; static AccessTools.FieldRef<object, int> frameOf, flightOf; static AccessTools.FieldRef<object, DeviceEx> deviceOf; static AccessTools.FieldRef<object, VkCommandPool> poolOf; static AccessTools.FieldRef<object, object> syncOf, rendererOf, encoderOf, statesOf, stateOf;
        static Slot[][] slots; static object owner; static CommandBuffer ownCommands; static VkFence ownFence; static int set, used, items, frame; static bool active, ready, swapped; [ThreadStatic] static bool goesOn, painting;
        public static long pictures, waits, sets; public static double waitMs; public static string problem = "";
        public static void Zero() { pictures = waits = sets = 0; waitMs = 0; }
        static bool Wanted => problem == "" && MapWork.Has(MapWork.Baking) && PlaidMod.Settings.speedBaking;

        static bool Ready()
        {
            if (ready) return true; if (baker == null || context == null || encoder == null) return false;
            AccessTools.FieldRef<object, T> F<T>(Type t, string n) => AccessTools.FieldRefAccess<object, T>(AccessTools.Field(t, n) ?? throw new Exception("the engine has no " + t.Name + "." + n));
            commandsOf = F<CommandBuffer>(baker, "_commandBuffer"); fenceOf = F<VkFence>(baker, "_fence"); frameOf = F<int>(baker, "_frameNumber"); deviceOf = F<DeviceEx>(baker, "_device"); poolOf = F<VkCommandPool>(baker, "_commandPool"); syncOf = F<object>(baker, "_sync"); rendererOf = F<object>(baker, "_renderer");
            encoderOf = F<object>(AccessTools.Field(baker, "_renderer").FieldType, "vkDrawEncoder"); flightOf = F<int>(AccessTools.Field(baker, "_renderer").FieldType, "currentFramesInFlight"); statesOf = F<object>(encoder, "frameStates"); stateOf = F<object>(encoder, "frameStateCur"); return ready = true;
        }
        static void Begin(object b)
        {
            var device = deviceOf(b); slots = new Slot[Sets][];
            for (int s = 0; s < Sets; s++)
            {
                slots[s] = new Slot[PerSet]; for (int i = 0; i < PerSet; i++)
                {
                    var how = new VkCommandBufferAllocateInfo(); how.CommandPool = poolOf(b); how.Level = VkCommandBufferLevel.Primary; slots[s][i].commands = device.AllocateCommandBuffer(how);
                    var signal = new VkFenceCreateInfo(); slots[s][i].done = device.CreateFence(in signal, device.VkAllocator);
                }
            }
            owner = b; set = 0; used = PerSet; items = 0;
        }
        static void WaitFor(ref Slot s)
        {
            if (!s.pending) return; s.pending = false; var d = deviceOf(owner); if (d.GetFenceStatus(s.done) == VkResult.Success) return;
            long t = Stopwatch.GetTimestamp(); DeviceExtensions.WaitForFence(d, s.done, -1); waits++; waitMs += (Stopwatch.GetTimestamp() - t) * 1e3 / Stopwatch.Frequency;
        }
        static void WaitAll() { if (slots != null && owner != null) foreach (var g in slots) for (int i = 0; i < g.Length; i++) WaitFor(ref g[i]); }
        static void Off(object b) { WaitAll(); active = false; used = PerSet; }
        static void Fail(Exception e) { problem = e.Message; MapWork.Fail("small pictures", e); }

        [HarmonyPatch]
        static class Patch_Picture
        {
            static bool Prepare(MethodBase original) { if (original != null) return true; if (!PlaidMod.Settings.speedBaking) return false; try { return Ready(); } catch (Exception e) { problem = e.Message; return false; } }
            static MethodBase TargetMethod() => AccessTools.DeclaredMethod(baker, "RecordAndSubmit");
            static VkResult Wait(Device device, VkFence done, nint most) => active ? VkResult.Success : DeviceExtensions.WaitForFence(device, done, most);
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code) => Crowd.Replace(code, "painting a small picture", (AccessTools.Method(typeof(DeviceExtensions), nameof(DeviceExtensions.WaitForFence)), new[] { new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(Patch_Picture), nameof(Wait))) }));
            // (the engine holds the painter's lock here)
            static void Prefix(object __instance, ICollection __1)
            {
                pictures++; goesOn = painting = false; if (!Wanted) { if (active) Off(__instance); return; }
                try
                {
                    if (owner != __instance) { if (active) Off(owner); Begin(__instance); }
                    if (!active) { active = true; used = PerSet; frame = frameOf(__instance); }
                    int n = __1.Count; if (used >= PerSet || used > 0 && items + n > MostItems) { frame++; sets++; set = (set + 1) % Sets; var g = slots[set]; for (int i = 0; i < g.Length; i++) WaitFor(ref g[i]); used = 0; items = 0; } else goesOn = true;
                    items += n; ref var s = ref slots[set][used++]; ownCommands = commandsOf(__instance); ownFence = fenceOf(__instance); swapped = true; commandsOf(__instance) = s.commands; fenceOf(__instance) = s.done; s.pending = true; frameOf(__instance) = frame - 1; painting = true;      // the engine adds one
                }
                catch (Exception e) { Fail(e); active = false; goesOn = painting = false; }
            }
            static void Finalizer(object __instance, Exception __exception)
            {
                goesOn = painting = false; if (!swapped) return; commandsOf(__instance) = ownCommands; fenceOf(__instance) = ownFence; swapped = false;      // everything else that uses them waits for the card itself
                if (__exception != null) { slots[set][used - 1].pending = false; try { Off(__instance); } catch { active = false; } Fail(__exception); return; }
                try { var e = encoderOf(rendererOf(__instance)); var all = (Array)statesOf(e); if (all.Length != Sets || !ReferenceEquals(all.GetValue(set), stateOf(e)) || flightOf(rendererOf(__instance)) != Sets) { Off(__instance); Fail(new Exception("the engine's room for numbers isn't the one chosen")); } } catch (Exception e) { Off(__instance); Fail(e); }
            }
        }
        // the three sets, as frames of the painter's own
        [HarmonyPatch]
        static class Patch_Sets
        {
            static bool Prepare() => PlaidMod.Settings.speedBaking && context != null; static MethodBase TargetMethod() => AccessTools.PropertyGetter(context, "FramesInFlight");
            static void Postfix(ref int __result) { if (active) __result = Sets; }
        }
        [HarmonyPatch]
        static class Patch_Set
        {
            static bool Prepare() => PlaidMod.Settings.speedBaking && context != null; static MethodBase TargetMethod() => AccessTools.PropertyGetter(context, "SubmissionFrameIndex");
            static void Postfix(ref int __result) { if (active) __result = set; }
        }
        // the next picture of the same set writes behind the last one instead of starting anew
        [HarmonyPatch]
        static class Patch_GoesOn
        {
            static bool Prepare() => PlaidMod.Settings.speedBaking && encoder != null; static MethodBase TargetMethod() => AccessTools.DeclaredMethod(encoder, "BeginFrame");
            static readonly Action<object> forget = Forget();
            static Action<object> Forget() { var m = AccessTools.Method(encoder, "InvalidateBoundState"); var d = new DynamicMethod("forget", typeof(void), new[] { typeof(object) }, typeof(SmallPictures).Module, true); var g = d.GetILGenerator(); g.Emit(OpCodes.Ldarg_0); g.Emit(OpCodes.Castclass, encoder); g.Emit(OpCodes.Call, m); g.Emit(OpCodes.Ret); return (Action<object>)d.CreateDelegate(typeof(Action<object>)); }
            // (how long material data is kept is set here as well: the runtime may have built the engine's own answer, one frame, into the caller long ago)
            static bool Prefix(object __instance)
            {
                if (!painting) return true; if (!ReferenceEquals(encoderOf(rendererOf(owner)), __instance)) return true; flightOf(rendererOf(owner)) = Sets; if (!goesOn) return true; forget(__instance); return false;
            }
        }
        // whoever reads a picture back, gives its room up or draws into it otherwise
        [HarmonyPatch]
        static class Patch_AllDone
        {
            static bool Prepare() => PlaidMod.Settings.speedBaking && baker != null;
            static IEnumerable<MethodBase> TargetMethods() { foreach (var n in new[] { "TryReadPixels", "RecordIntoTarget", "DestroyTarget", "ReleaseDepth" }) yield return AccessTools.DeclaredMethod(baker, n); }
            static void Prefix(object __instance) { if (!active || owner != __instance) return; lock (syncOf(__instance)) WaitAll(); }
        }
        [HarmonyPatch]
        static class Patch_End
        {
            static bool Prepare() => PlaidMod.Settings.speedBaking && baker != null; static MethodBase TargetMethod() => AccessTools.DeclaredMethod(baker, "Dispose");
            static void Prefix(object __instance)
            {
                if (owner != __instance) return; try { lock (syncOf(__instance)) { Off(__instance); var d = deviceOf(__instance); foreach (var g in slots) foreach (var s in g) d.DestroyFence(s.done, d.VkAllocator); slots = null; owner = null; } } catch (Exception e) { Fail(e); }
            }
        }
        internal static void Stop() { var b = owner; if (b == null || !active) return; try { lock (syncOf(b)) Off(b); } catch (Exception e) { Fail(e); } }
        public static string Report() => "small pictures: " + (problem != "" ? "PROBLEM " + problem + "; " : "") + $"{pictures:N0}" + (Wanted ? $" in {sets:N0} sets, waited for the graphics card {waits:N0} times, {waitMs:0.0} ms" : ", each waited for");
    }
}
