using BrimDeck.Core;

internal static class EdgeFrameTests
{
    internal static void Run(Action<string, bool> check)
    {
        var work = new DipRect(0, 0, 1920, 1032);
        var top = EdgeFrame.For(ScreenEdge.Top, 1920, 1080, work);
        var bottom = EdgeFrame.For(ScreenEdge.Bottom, 1920, 1080, work);
        var left = EdgeFrame.For(ScreenEdge.Left, 1920, 1080, work);
        var right = EdgeFrame.For(ScreenEdge.Right, 1920, 1080, work);
        check("Edge frames map monitor bounds and notch placement for all four edges",
            top.Monitor == new DipRect(0, 0, 1920, 1080) && top.FromScreen(work) == work && !top.Across
            && bottom.Line == 1032 && bottom.Monitor == new DipRect(0, 0, 1920, 1032) && bottom.ToScreen(new DipRect(841, 0, 238, 32)) == new DipRect(841, 1000, 238, 32)
            && left.Across && right.Across && left.Monitor == new DipRect(0, 0, 1080, 1920) && left.FromScreen(work) == new DipRect(0, 0, 1032, 1920)
            && left.ToScreen(new DipRect(400, 0, 238, 56)) == new DipRect(0, 400, 56, 238)
            && right.ToScreen(new DipRect(400, 0, 238, 56)) == new DipRect(1864, 400, 56, 238));

        var sample = new DipRect(120, 30, 300, 90);
        static (double X, double Y) Apply((double M11, double M12, double M21, double M22) m, double x, double y) => (x * m.M11 + y * m.M21, x * m.M12 + y * m.M22);
        check("Rectangles, movement vectors and Matrix/Upright transforms round-trip on every edge",
            new[] { top, bottom, left, right }.All(frame => frame.ToScreen(frame.FromScreen(sample)) == sample && frame.FromScreen(frame.ToScreen(sample)) == sample
                && frame.ToScreen(frame.FromScreen(5, -7).X, frame.FromScreen(5, -7).Y) == (5, -7)
                && Apply(frame.Matrix, 2, 3) == frame.ToScreen(2, 3) && Apply(frame.Upright, Apply(frame.Matrix, 2, 3).X, Apply(frame.Matrix, 2, 3).Y) == (2, 3))
            && bottom.FromScreen(0, -10) == (0, 10) && left.FromScreen(10, 0) == (0, 10) && right.FromScreen(-10, 0) == (0, 10));

        var leftBar = EdgeFrame.For(ScreenEdge.Left, 1920, 1080, new DipRect(60, 0, 1860, 1080));
        check("Side taskbar shifts frame edge; missing work area uses monitor edge and unknown edge defaults to top",
            leftBar.Line == 60 && leftBar.Monitor == new DipRect(0, 0, 1080, 1860) && leftBar.ToScreen(new DipRect(0, 0, 10, 20)) == new DipRect(60, 0, 20, 10)
            && EdgeFrame.For(ScreenEdge.Bottom, 1920, 1080, new DipRect(double.NaN, 0, 0, 0)).Line == 1080
            && EdgeFrame.For((ScreenEdge)9, 1920, 1080, work).Edge == ScreenEdge.Top);

        var settings = new DeckSettings { NotchWidth = 300, NotchHeight = 32 };
        var frameMonitor = left.Monitor; var frameWork = left.FromScreen(work);
        var side = CollapsedGeometry.Resolve(settings, CompactStyle.Notch, frameMonitor, frameWork, column: 44);
        var thin = CollapsedGeometry.Resolve(settings, CompactStyle.Notch, frameMonitor, frameWork, column: 10);
        var big = CollapsedGeometry.Resolve(new DeckSettings { NotchWidth = 300, NotchHeight = 48 }, CompactStyle.Notch, frameMonitor, frameWork, column: 66);
        check("Side notch depth fits padded column at scale, respects minimum height and clamps to monitor depth",
            side.Surface.Height == 60 && side.Scale == 1 && side.Surface.Width == 300 && thin.Surface.Height == 32
            && big.Scale == 1.5 && big.Surface.Height == 66 + 24
            && CollapsedGeometry.Resolve(settings, CompactStyle.Notch, new DipRect(0, 0, 1080, 50), new DipRect(0, 0, 1080, 50), column: 400).Surface.Height == 50);

        check("CompactColumn width respects fixed parts, reading cap, scale and non-finite inputs",
            CompactColumn.Width(1, [20, 33.2], []) == 36 && CompactColumn.Width(1, [50.4], [30]) == 51
            && CompactColumn.Width(1, [20], [120]) == 84 && CompactColumn.Width(2, [20], []) == 72
            && CompactColumn.Width(1, [double.NaN], [double.PositiveInfinity]) == 36);

        var stack = CompactColumn.Stack([20, 24, 12], 8);
        check("CompactColumn arranges rings, stacks parts and centers or glides columns",
            CompactColumn.Rings(5, 12, 6, 44) == (2, 3) && CompactColumn.Rings(3, 12, 6, 48) == (3, 1) && CompactColumn.Rings(2, 12, 6, 5) == (1, 2) && CompactColumn.Rings(0, 12, 6, 44) == (0, 0)
            && stack.Tops.SequenceEqual([0d, 28, 60]) && stack.Length == 72 && CompactColumn.Stack([], 8).Length == 0
            && CompactColumn.Place(72, 100) == (14, 0) && CompactColumn.Place(130, 100) == (0, 30) && CompactColumn.Place(double.NaN, 10) == (5, 0));

        var table = new List<CompactReading>
        {
            new() { Item = CompactMonitorItems.Cpu }, new() { Item = CompactMonitorItems.Upload },
            new() { Item = CompactMonitorItems.Storage, Visible = false }, new() { Item = CompactMonitorItems.Power },
        };
        var none = table.Select(reading => { var copy = reading.Copy(); copy.Visible = false; return copy; }).ToList();
        check("CompactColumn shows only visible readings, falling back to CPU when none is visible",
            CompactColumn.Readings(table).Select(reading => reading.Item).SequenceEqual([CompactMonitorItems.Cpu, CompactMonitorItems.Upload, CompactMonitorItems.Power])
            && CompactColumn.Readings(none).Select(reading => reading.Item).SequenceEqual([CompactMonitorItems.Cpu]));
    }
}
