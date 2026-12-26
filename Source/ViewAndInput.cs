using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace GoneToPlaid
{
    // Drawing follows the view: every frame the game works out where each pawn of the map is drawn (its smooth step
    // from cell to cell), then throws away those outside the view. Here that is done for the pawns in the view and half
    // a screen around it; one farther away is sorted out by the cell it stands on. Its place, job and everything else go
    // on as before. When the view comes near, the game itself sets its drawn place to where it is, half a screen before
    // it can be seen.
    [HarmonyPatch(typeof(DynamicDrawManager), "ComputeCulledThings")]
    public static class DrawNearView
    {
        static int frame = -1; static CellRect near; static bool on;
        public static long skipped, drawn;

        static IntVec3 CellOf(Thing t)
        {
            if (frame != Time.frameCount)
            {
                frame = Time.frameCount; on = PlaidMod.Settings.speedDrawNear;
                near = Find.CameraDriver.CurrentViewRect;
                near = near.ExpandedBy(Math.Max(10, Math.Max(near.Width, near.Height) / 2));
            }
            if (on)
            {
                var p = t.Position;
                if (!near.Contains(p) && t.Spawned) { skipped++; return p; }
                drawn++;
            }
            return t.DrawPos.ToIntVec3();
        }

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
        {
            var l = new List<CodeInstruction>(code); int done = 0;
            var pos = AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.DrawPos)); var cell = AccessTools.Method(typeof(IntVec3Utility), nameof(IntVec3Utility.ToIntVec3));
            for (int i = 0; i + 1 < l.Count; i++)
                if (l[i].Calls(pos) && l[i + 1].Calls(cell))
                {
                    l[i].opcode = OpCodes.Call; l[i].operand = AccessTools.Method(typeof(DrawNearView), nameof(CellOf));
                    l[i + 1].opcode = OpCodes.Nop; l[i + 1].operand = null; done++;
                }
            if (done != 1) Log.Warning("[Gone to Plaid] Drawing near the view: the game's code looks different here (" + done + " places); left as it is.");
            return done == 1 ? l : code;
        }
        public static string Describe() => $"pawns' drawn places worked out {drawn:N0}, left out far from the view {skipped:N0}";
    }

    // Clicks don't wait for a full frame of ticks: at top speed the game keeps starting ticks until 45 ms have passed and
    // only then draws and reads the mouse again. Here, after each tick, it looks whether a mouse button is down (or was
    // pressed since the last look); if so no more ticks are started in that frame, so the click, or the selection box
    // being drawn, is dealt with at once. With no button in use the full time is spent on ticks, as before. A tick is
    // never cut short, and what ticks do is not touched.
    [HarmonyPatch(typeof(TickManager), nameof(TickManager.TickManagerUpdate))]
    public static class MouseFirst
    {
        [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
        static bool noApi; static long until; public static long cut;
        const float Full = 45.4545441f;

        static float Limit()
        {
            if (noApi || !PlaidMod.Settings.mouseFirst || Benchmark.Bench.Running) return LongTicks.Limit(Full);
            try
            {
                long now = Stopwatch.GetTimestamp();
                bool used = Application.isFocused && ((GetAsyncKeyState(1) | GetAsyncKeyState(2) | GetAsyncKeyState(4)) & 0x8001) != 0;
                if (used) until = now + Stopwatch.Frequency * 150 / 1000;     // the frames that show the result, too
                if (now < until) { cut++; return -1f; }
            }
            catch { noApi = true; }
            return LongTicks.Limit(Full);
        }

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
        {
            var l = new List<CodeInstruction>(code); int done = 0;
            foreach (var c in l)
                if (c.opcode == OpCodes.Ldc_R4 && c.operand is float f && Math.Abs(f - Full) < 0.01f) { c.opcode = OpCodes.Call; c.operand = AccessTools.Method(typeof(MouseFirst), nameof(Limit)); done++; }
            if (done != 1) Log.Warning("[Gone to Plaid] Mouse first: the game's code looks different here (" + done + " places).");
            return l;
        }
    }

    // more time for ticks at the two highest speeds, or as much as is left of a picture (see Limits; the patch above asks for it)
    public static class LongTicks { public static bool Force; internal static float Limit(float usual) => Limits.Milliseconds(usual); }
}
