using UnityEngine;
using Verse;

namespace GoneToPlaid.Benchmark
{
    // The performance benchmark, opened with its button on the main menu. The mod's settings are another page (Options, Mod settings).
    public sealed class BenchWindow : Window
    {
        public BenchWindow() { doCloseX = doCloseButton = closeOnClickedOutside = absorbInputAroundWindow = true; closeOnAccept = false; }
        public override Vector2 InitialSize => new Vector2(Mathf.Min(900f, UI.screenWidth - 40f), Mathf.Min(760f, UI.screenHeight - 40f));
        public override void DoWindowContents(Rect rect)
        {
            Text.Font = GameFont.Medium; Widgets.Label(new Rect(rect.x, rect.y, rect.width - 40f, 36f), "Performance benchmark"); Text.Font = GameFont.Small;
            PlaidMod.Instance.BenchmarkPage(new Rect(rect.x, rect.y + 42f, rect.width, rect.height - 42f - Window.CloseButSize.y - 12f));
        }
        public override void PreClose() { base.PreClose(); try { PlaidMod.Instance.WriteSettings(); } catch { } }
    }
}
