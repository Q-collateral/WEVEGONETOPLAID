using System;
using System.Reflection;
using HarmonyLib;
using RimWorld.Planet;
using Verse;

namespace GoneToPlaid
{
    // Map Preview works on a thread of its own. When another planet is made (or the game is left) while it is at a preview, the planet that preview belongs to is gone: every step that was still to come asked for a tile
    // that isn't there any more, and each of them put a red error into the log. Nobody will see that picture: what is left of it isn't made, and the new planet gets the processor for itself.
    public static class PreviewGone
    {
        [ThreadStatic] static World from; static MethodBase at; public static long stopped; [ThreadStatic] static bool counted;
        static World Now => Current.CreatingWorld ?? Current.Game?.World;
        internal static void PutIn(Harmony h)
        {
            if (at != null && Harmony.GetPatchInfo(at)?.Owners.Contains(h.Id) == true) return; var g = AccessTools.TypeByName("MapPreview.MapPreviewGenerator"); at = g == null ? null : AccessTools.DeclaredMethod(g, "GenerateContentsIntoPreview"); if (at == null) return;
            try { h.Patch(at, prefix: new HarmonyMethod(typeof(PreviewGone), nameof(Begin)) { priority = Priority.First }, finalizer: new HarmonyMethod(typeof(PreviewGone), nameof(End))); } catch (Exception e) { at = null; Log.Warning("[Gone to Plaid] Previews of a planet that is gone: " + (e.InnerException ?? e).Message); }
        }
        internal static void Begin() { from = Now; counted = false; }
        internal static void End() { from = null; }
        // true: this thread is making a preview, and its planet isn't the one there is now
        internal static bool Over() { var w = from; if (w == null || ReferenceEquals(w, Now)) return false; if (!counted) { counted = true; stopped++; } return true; }
        public static string Report() => stopped == 0 ? "" : $"; {stopped} previews stopped because their planet was gone";
    }
}
