using System;
using System.Collections;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace GoneToPlaid
{
    /// <summary>
    /// While a map is generated the game's own window only shows the loading screen, but it draws it as often as it can:
    /// the list of active mods on it (with 150-odd mods) is rebuilt every frame. On the 16-level map that made about
    /// 18 GB of garbage in 19 minutes (13 GB of it text), and the generation thread has to stop for every collection of
    /// it. The screen also leaked: every frame adds the mouse-over areas of that list to the game's mouse-over sound list,
    /// which is only emptied by the normal frame update the game skips during loading (it grew to a 512 MB array).
    /// While a map is being generated behind the loading screen, the screen is drawn at most 30 times a second (the game draws it as fast as your monitor refreshes) and the
    /// mouse-over list is emptied each frame. Everything goes back to normal when the loading screen goes away.
    /// </summary>
    internal static class LoadingScreenLight
    {
        const int LoadingFps = 30;
        static readonly IList frameCalls = FindList();
        static bool capped; static int savedFps;
        public static long cleared; public static int caps;

        static IList FindList()
        {
            try { return AccessTools.Field(Named.Type("Verse.Sound.MouseoverSounds"), "frameCalls")?.GetValue(null) as IList; } catch { return null; }
        }

        static bool On => PlaidMod.Settings == null || PlaidMod.Settings.lightLoadingScreen;

        [HarmonyPatch(typeof(LongEventHandler), nameof(LongEventHandler.LongEventsOnGUI))]
        static class Patch_GUI
        {
            static void Postfix()
            {
                try
                {
                    if (!LongEventHandler.ShouldWaitForEvent || frameCalls == null) return;
                    if (frameCalls.Count > 256) { cleared += frameCalls.Count; frameCalls.Clear(); }
                }
                catch { }
            }
        }

        [HarmonyPatch(typeof(LongEventHandler), nameof(LongEventHandler.LongEventsUpdate))]
        static class Patch_Update
        {
            static void Postfix()
            {
                try
                {
                    bool want = On && LongEventHandler.ShouldWaitForEvent && MapGenerator.mapBeingGenerated != null;
                    if (want && !capped)
                    {
                        savedFps = Application.targetFrameRate;
                        if (savedFps <= 0 || savedFps > LoadingFps) { Application.targetFrameRate = LoadingFps; capped = true; caps++; }
                    }
                    else if (!want && capped)
                    {
                        Application.targetFrameRate = savedFps;
                        capped = false;
                    }
                }
                catch { }
            }
        }

        public static string Summary() => $"loading screen: drawn at most {LoadingFps} times a second while a map is generated ({caps} times so far); {cleared:N0} stale mouse-over areas emptied";
    }
}
