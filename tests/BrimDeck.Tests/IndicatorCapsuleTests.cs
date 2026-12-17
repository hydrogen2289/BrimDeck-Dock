using System.Text.Json;
using BrimDeck.Core;

// The indicator that opens into the capsule or the notch (DeckSettings.LineOpens): setting, quota demand, peek state, and placement.
internal static class IndicatorCapsuleTests
{
    internal static void Run(Action<string, bool> check)
    {
        var saved = JsonSerializer.Deserialize<DeckSettings>(JsonSerializer.Serialize(new DeckSettings { LineOpens = IndicatorOpens.Notch }))!;
        var unknown = new DeckSettings { LineOpens = (IndicatorOpens)9 }; unknown.Normalize();
        check("LineOpens defaults to Panel (including legacy files), survives save and falls back from unknown values",
            new DeckSettings().LineOpens == IndicatorOpens.Panel
            && JsonSerializer.Deserialize<DeckSettings>("""{"Style":2}""")!.LineOpens == IndicatorOpens.Panel
            && saved.LineOpens == IndicatorOpens.Notch && unknown.LineOpens == IndicatorOpens.Panel);

        var notch = new DeckSettings { Style = CompactStyle.Notch, NotchSummary = false, CapsuleSummary = true, UsagePage = false, Maximized = WindowBehavior.Normal,
            Borderless = WindowBehavior.Normal, Exclusive = WindowBehavior.Normal, Occupied = WindowBehavior.Normal, LineOpens = IndicatorOpens.Capsule };
        var rule = notch.Copy(); rule.Maximized = WindowBehavior.Line;
        var appRule = notch.Copy(); appRule.FullscreenRules = [new FullscreenRule("Game") { Exclusive = WindowBehavior.Line }];
        var line = notch.Copy(); line.Style = CompactStyle.Line;
        var toNotch = line.Copy(); toNotch.LineOpens = IndicatorOpens.Notch;
        bool notchQuotaBefore = toNotch.QuotaWanted;
        toNotch.NotchSummary = true;
        var off = line.Copy(); off.LineOpens = IndicatorOpens.Panel;
        check("Quota demand follows the target island only when an indicator can open into it",
            !notch.IndicatorMayShow && notch.IslandFromIndicator is null && !notch.QuotaWanted
            && rule.IndicatorMayShow && rule.IslandFromIndicator == CompactStyle.Capsule && rule.QuotaWanted
            && appRule.IndicatorMayShow && appRule.QuotaWanted
            && toNotch.IslandFromIndicator == CompactStyle.Notch && !notchQuotaBefore && toNotch.QuotaWanted
            && off.IslandFromIndicator is null && !off.QuotaWanted);

        var peek = new IndicatorPeek();
        bool started = !peek.Active && peek.Begin() && peek.Active && !peek.Begin();
        bool ended = peek.End() && !peek.Active && peek.Resting && !peek.End();
        peek.Observe(true);
        bool stayedResting = peek.Resting && !peek.Begin();
        peek.Observe(false);
        check("IndicatorPeek begins once, ends into resting, and wakes only after the pointer leaves",
            started && ended && stayedResting && !peek.Resting && peek.Begin());

        var work = new DipRect(0, 0, 1920, 1032);
        static bool Near(double a, double b) => Math.Abs(a - b) < 1e-6;
        static bool Inside(DipRect r, DipRect area) => r.X >= area.X - 1e-6 && r.Y >= area.Y - 1e-6 && r.Right <= area.Right + 1e-6 && r.Bottom <= area.Bottom + 1e-6;
        var left = IndicatorCapsule.Place(new DipRect(0, 400, 4, 200), ScreenEdge.Left, 240, 32, 5, work);
        var corner = IndicatorCapsule.Place(new DipRect(0, 0, 60, 4), ScreenEdge.Top, 240, 32, 5, work);
        var low = IndicatorCapsule.Place(new DipRect(0, 1000, 4, 32), ScreenEdge.Left, 240, 32, 5, work);
        var overTaskbar = IndicatorCapsule.Place(new DipRect(860, 0, 200, 4), ScreenEdge.Top, 240, 32, 5, new DipRect(0, 48, 1920, 1032));
        check("IndicatorCapsule places the capsule within the work area from corners, sides and top taskbar",
            Near(corner.X, 0) && Inside(corner, work) && Near(low.Bottom, 1032) && Inside(low, work) && Near(overTaskbar.Y, 53));

        check("IndicatorCapsule clamps oversized capsules and handles empty work area or NaN line",
            IndicatorCapsule.Place(new DipRect(860, 0, 200, 4), ScreenEdge.Top, 5000, 2000, 5, work) == work
            && IndicatorCapsule.Place(new DipRect(0, 0, 10, 4), ScreenEdge.Top, 240, 32, 5, new DipRect(0, 0, 0, 0)).Width == 0
            && IndicatorCapsule.Place(new DipRect(double.NaN, double.NaN, 0, 0), ScreenEdge.Top, 240, 32, 5, work).X == 840);

        var rightFrame = EdgeFrame.For(ScreenEdge.Right, 1920, 1080, work, true);
        var reach = IndicatorCapsule.LineReach(rightFrame, new DipRect(440, 4, 200, 4));
        var rightHolds = IndicatorCapsule.Holds(reach, IndicatorCapsule.Place(rightFrame.ToScreen(new DipRect(440, 4, 200, 4)), ScreenEdge.Right, 240, 32, 5, work));
        check("Holds spans line, capsule and edge reach, or capsule alone without a line",
            IndicatorCapsule.Holds(new DipRect(0, 400, 4, 200), left) == new DipRect(0, 400, 245, 200)
            && IndicatorCapsule.Holds(new DipRect(0, 0, 0, 0), left) == left
            && Near(reach.Right, 1920) && Near(reach.X, 1910)
            && Near(rightHolds.Right, 1920) && rightHolds.Y <= 440 && rightHolds.Bottom >= 640);
    }
}
