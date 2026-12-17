using BrimDeck.Core;

// The collapsed row's spacing (CompactSpacing) and drag-resize flow (RowFlow): uniform gaps, lyric room priority,
// carousel windows, ring/reading sharing, smooth flowing reveal, cut-edge fading, and auto-width content sizing.
internal static class CompactSpacingTests
{
    internal static void Run(Action<string, bool> check)
    {
        Arrange(check);
        Windows(check);
        Share(check);
        DragFlow(check);
        Required(check);
        check("Quota details scroll a wide label beside a reading", CompactSpacing.DetailSlots([500], 12, 16, 140, 40).SequenceEqual([100d]));
        check("Quota details retain whole items when they fit", CompactSpacing.DetailSlots([45, 48], 12, 16, 140, 40).SequenceEqual([45d, 48d]));
    }

    private static bool Even(CompactSpacing.Placement place, double width, double dpi)
    {
        int n = place.Left.Length;
        bool whole = place.Left.Concat(place.Room).Append(place.Gap).All(v => Math.Abs(v * dpi - Math.Round(v * dpi)) < 1e-6);
        bool even = Enumerable.Range(0, Math.Max(0, n - 1)).All(i => Math.Abs(place.Left[i + 1] - place.Left[i] - place.Room[i] - place.Gap) < 1e-6);
        bool inside = n == 0 || place.Left[0] >= -1e-9 && place.Left[^1] + place.Room[^1] <= width + 1e-6;
        return whole && even && inside;
    }

    private static void Arrange(Action<string, bool> check)
    {
        CompactSpacing.Part[] parts = [new(20), new(0), new(52), new(18), new(40)];
        var place = CompactSpacing.Arrange(parts, 1, 100, 18, 400, 8, 1, 1);
        var tight = CompactSpacing.Arrange(parts, 1, 100, 18, 150, 8, 1, 1);
        check("Compact spacing: gaps stay uniform and narrow alike when short of room while keeping minimum title width",
            Even(place, 400, 1) && Even(tight, 150, 1) && tight.Room[1] >= 18 && tight.Gap < 8);
        CompactSpacing.Part[] lyricRow = [new(20), new(0), new(18)];
        var line = CompactSpacing.Arrange(lyricRow, 1, 300, 18, 354, 8, 1, 1, 300);
        var fixedFirst = CompactSpacing.Arrange(lyricRow, 1, 300, 18, 354, 8, 1, 1);
        check("Compact spacing: a lyric given its line's room takes it before the gaps widen", line.Room[1] == 300 && line.Gap == 8 && Even(line, 354, 1)
            && fixedFirst.Room[1] == 284 && fixedFirst.Gap == 16);
    }

    private static void Windows(Action<string, bool> check)
    {
        double[] widths = [30, 40, 20, 50];
        check("Compact carousel: the window holds whole items from the first, and the strip moves to the item from which the rest fits",
            CompactSpacing.Window(widths, 8, 100) == (2, 78, 1, 86) && CompactSpacing.Window(widths, 8, 164) == (4, 164, 3, 0)
            && CompactSpacing.Window(widths, 8, 29) == (0, 0, 0, 0) && CompactSpacing.Window([], 8, 100) == (0, 0, 0, 0) && CompactSpacing.Window(widths, 8, double.NaN) == (0, 0, 0, 0));
    }

    private static void Share(Action<string, bool> check)
    {
        double[] rings = [12, 12, 12, 12], readings = [42, 50, 42, 45, 45, 70];
        var some = CompactSpacing.Share(rings, 8, readings, 6, 200);
        var all = CompactSpacing.Share(rings, 8, readings, 6, 72 + 324);
        check("Compact share: short of room rings and readings share space and scroll; with enough room nothing scrolls",
            some.First.Count == 3 && some.First.Travel > 0 && some.Second.Count == 3 && some.Second.Travel > 0 && some.First.Window + some.Second.Window <= 200
            && all.First == (4, 72, 3, 0) && all.Second == (6, 324, 5, 0));
    }

    // Merged from CompactDragTests (regression 341d1694): smooth reveal while dragging width and cut-edge fading.
    private static void DragFlow(Action<string, bool> check)
    {
        double[] rings = [12, 12, 12, 12];
        double[] readings = [48, 58, 52, 50];
        var previous = CompactSpacing.ShareFlowing(rings, 8, readings, 10, 0);
        bool smooth = true;
        for (int room = 1; room <= 360; room++)
        {
            var current = CompactSpacing.ShareFlowing(rings, 8, readings, 10, room);
            double used = current.First.Window + current.Second.Window;
            double old = previous.First.Window + previous.Second.Window;
            smooth &= used <= room && used >= old - 1e-9 && used - old <= 1 + 1e-9;
            previous = current;
        }
        check("Dragging slowly reveals items smoothly without jumping, and only a cut item fades at its edge",
            smooth && CompactSpacing.CutFade([40, 30], 10, 40, 6) == 0 && CompactSpacing.CutFade([40, 30], 10, 53, 6) > 0);
        var flow = new RowFlow();
        flow.NoteChange(0);
        flow.NoteChange(.1);
        flow.Advance(.1, false, false);
        bool immediate = flow.Value == 1;
        flow.Advance(.1 + RowFlow.Hold + .01, false, false);
        check("RowFlow applies immediately without animation and settles after resizing stops", immediate && flow.Value == 0 && !flow.Holding);
    }

    private static void Required(Action<string, bool> check)
    {
        bool holds = true;
        foreach (double scale in new[] { 1, 1.5 })
            foreach (double height in new[] { 24d, 27, 28, 32, 45 })
            {
                var shape = CollapsedGeometry.Resolve(new DeckSettings { NotchHeight = height, NotchAutoWidth = true }, CompactStyle.Notch,
                    new DipRect(0, 0, 1152, 2048), new DipRect(0, 0, 1152, 2048), 1, 300, 0, scale, 60);
                holds &= Math.Min(shape.ContentWidth, shape.Surface.Width - 2 * (shape.Shoulder + shape.BottomRadius)) >= 300 - 1e-9;
            }
        check("Compact required: an auto-width notch's content area holds the content at every scale and height", holds);
    }
}
