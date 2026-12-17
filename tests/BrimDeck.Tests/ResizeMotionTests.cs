using BrimDeck.Core;

// Resizing the monitor page by dragging: layout hysteresis without flip-flop, graph-only stretching within a step,
// and foot alignment holding during drag then easing smoothly after settling.
static class ResizeMotionTests
{
    private const double Frame = 1 / 60.0, Step = 2;

    public static void Run(Action<string, bool> check)
    {
        Hysteresis(check);
        Parts(check);
        Foot(check);
    }

    private static List<MonitorLayout> Sweep(IEnumerable<double> heights, double width, int drives, bool hysteresis)
    {
        MonitorLayout? shown = null;
        var layouts = new List<MonitorLayout>();
        foreach (double height in heights)
        {
            shown = hysteresis ? MonitorLayout.For(width, height, true, drives, shown) : MonitorLayout.For(width, height, true, drives);
            layouts.Add(shown);
        }
        return layouts;
    }
    private static int Changes(List<MonitorLayout> layouts) => layouts.Zip(layouts.Skip(1)).Count(pair => pair.First != pair.Second);
    private static IEnumerable<double> Range(double from, double to, double step)
    {
        for (double value = from; step > 0 ? value <= to : value >= to; value += step) yield return value;
    }

    private static void Hysteresis(Action<string, bool> check)
    {
        bool stepsClean = true, steady = true;
        foreach (int drives in new[] { 0, 2, 5 })
            foreach (double width in new[] { 450.0, 700 })
            {
                var up = Range(100, 420, Step).ToList();
                int plain = Changes(Sweep(up, width, drives, hysteresis: false)), held = Changes(Sweep(up, width, drives, hysteresis: true));
                var down = Sweep(Range(420, 100, -Step), width, drives, hysteresis: true);
                stepsClean &= held <= plain && held > 0 && (down[^1] == MonitorLayout.For(width, 100, true, drives) || Changes(down) <= plain);
                foreach (double edge in up.Where((height, i) => i > 0 && MonitorLayout.For(width, height, true, drives) != MonitorLayout.For(width, up[i - 1], true, drives)))
                {
                    var wobble = Sweep(new[] { edge - 20, edge + 2 * MonitorLayout.Hysteresis }.Concat(Enumerable.Range(0, 30).Select(i => edge + (i % 2 == 0 ? 3 : -3))), width, drives, hysteresis: true);
                    steady &= Changes(wobble.Skip(4).ToList()) == 0;
                }
            }
        check("Resize hysteresis takes each layout step cleanly across widths/drives and does not flip-flop on wobble",
            stepsClean && steady
            && MonitorLayout.For(700, 330, true, 2, MonitorLayout.For(700, 140, true, 2)) == MonitorLayout.For(700, 330, true, 2));
    }

    private static void Parts(Action<string, bool> check)
    {
        bool smooth = true;
        foreach (int drives in new[] { 0, 2, 3 })
        {
            int steps = 0;
            MonitorLayout? shown = null; IReadOnlyList<(double Top, double Height)>? before = null; double previous = 0;
            foreach (double height in Range(110, 400, Step))
            {
                var layout = MonitorLayout.For(700, height, true, drives, shown);
                var parts = layout.Parts(height);
                if (layout != shown) { steps++; shown = layout; before = parts; previous = height; continue; }
                double grown = height - previous;
                smooth &= parts[0] == before![0] && Math.Abs(parts[1].Height - before[1].Height - grown) < 1e-9 && parts[1].Top == before[1].Top
                    && Math.Abs(parts[2].Top - before[2].Top - grown) < 1e-9 && parts[2].Height == before[2].Height
                    && Math.Abs(parts[3].Top - before[3].Top - grown) < 1e-9 && parts[3].Height == before[3].Height;
                before = parts; previous = height;
            }
            smooth &= steps > 1;
        }
        var page = MonitorLayout.For(700, 290, true, 2);
        var held = page.Parts(290, foot: 10);
        check("Within a step only the graph stretches; foot room comes from the graph and drive rows stay tighter than list rows",
            smooth && Math.Abs(page.Parts(290)[1].Height - held[1].Height - 10) < 1e-9 && held[3].Height == page.Parts(290)[3].Height
            && page.StorageLines == 2 && held[3].Height == 8 + 2 * page.StorageRow && page.StorageRow < page.RowHeight);
    }

    private static void Foot(Action<string, bool> check)
    {
        var foot = new FootAlignment();
        double now = 100, row = 22, listHead = MonitorLayout.ListHead;
        double ListFoot(double height) => height - listHead - Math.Floor((height - listHead) / row) * row;
        foot.Resize(ListFoot(200), now);
        double start = foot.At(now), most = 0, last = start;
        bool held = Math.Abs(start - ListFoot(200)) < 1e-9;
        for (double height = 200; height <= 320; height += Step)
        {
            now += Frame;
            foot.Resize(ListFoot(height), now);
            foot.Step(now, motion: true);
            held &= foot.At(now) == start;
        }
        double target = ListFoot(320);
        int frames = 0;
        while (foot.Step(now += Frame, motion: true) && frames++ < 200)
        {
            double at = foot.At(now);
            most = Math.Max(most, Math.Abs(at - last)); last = at;
        }
        var still = new FootAlignment();
        still.Resize(5, 0); still.Resize(15, 0.01);
        while (still.Step(0.01 + FootAlignment.Settle, motion: false)) { }
        check("FootAlignment holds during resize, eases smoothly (<=2 DIP/frame) after settling, and snaps without animations",
            held && Math.Abs(foot.At(now) - target) < 1e-6 && frames > 5 && most <= 2 && Math.Abs(still.At(1) - 15) < 1e-9);
    }
}
