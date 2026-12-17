using BrimDeck.Core;

// Moving the collapsed notch or capsule by dragging it (CollapsedMove): edge selection, snapping guides,
// taskbar anchoring, and drop-position persistence.
internal static class CollapsedMoveTests
{
    internal static void Run(Action<string, bool> check)
    {
        var work = new DipRect(0, 0, 1920, 1032);
        const double W = 1920, H = 1080;

        check("The notch hangs from the edge nearest the pointer and keeps its edge within hysteresis",
            CollapsedMove.NearestEdge(900, 10, W, H, ScreenEdge.Top) == ScreenEdge.Top
            && CollapsedMove.NearestEdge(900, 1040, W, H, ScreenEdge.Top) == ScreenEdge.Bottom
            && CollapsedMove.NearestEdge(5, 500, W, H, ScreenEdge.Top) == ScreenEdge.Left
            && CollapsedMove.NearestEdge(1915, 500, W, H, ScreenEdge.Bottom) == ScreenEdge.Right
            && CollapsedMove.NearestEdge(110, 140, W, H, ScreenEdge.Top) == ScreenEdge.Top
            && CollapsedMove.NearestEdge(140, 110, W, H, ScreenEdge.Left) == ScreenEdge.Left
            && CollapsedMove.NearestEdge(60, 140, W, H, ScreenEdge.Top) == ScreenEdge.Left);

        var (mid, held) = CollapsedMove.NotchAlong(965, 238, W);
        var (free, freeHeld) = CollapsedMove.NotchAlong(990, 238, W);
        check("Along an edge the notch snaps to center within reach, follows outside, clamps at ends, and centers when oversized",
            held && mid == 960 && !freeHeld && free == 990
            && CollapsedMove.NotchAlong(-50, 238, W).Centre == 119 && CollapsedMove.NotchAlong(5000, 238, H).Centre == H - 119
            && CollapsedMove.NotchAlong(10, 2000, W).Centre == 960);

        double offset = CollapsedMove.NotchOffset(400, CollapsedMove.Span(ScreenEdge.Left, W, H));
        var settings = new DeckSettings { NotchEdge = ScreenEdge.Left, NotchOffsetX = offset, NotchAutoWidth = false };
        var frame = EdgeFrame.For(ScreenEdge.Left, W, H, work);
        var shape = CollapsedGeometry.Resolve(settings, CompactStyle.Notch, frame.Monitor, frame.FromScreen(work), column: 40);
        check("The saved offset puts the notch's centre where it was dropped, on a side edge too",
            Math.Abs(shape.Surface.X + shape.Surface.Width / 2 - 400) < 1e-9 && frame.ToScreen(shape.Surface).X == 0);

        var topBarWork = new DipRect(0, 48, 1920, 1032);
        var under = EdgeFrame.For(ScreenEdge.Top, W, H, topBarWork, overTaskbar: false);
        check("Taskbar anchoring selects Screen over a taskbar, Taskbar elsewhere, and null without one; top frame supports both",
            CollapsedMove.AnchorAt(ScreenEdge.Bottom, 500, 1050, W, H, work) == EdgeAnchor.Screen
            && CollapsedMove.AnchorAt(ScreenEdge.Bottom, 500, 1020, W, H, work) == EdgeAnchor.Taskbar
            && CollapsedMove.AnchorAt(ScreenEdge.Top, 500, 5, W, H, work) is null
            && CollapsedMove.Line(ScreenEdge.Bottom, true, W, H, work) == H && CollapsedMove.Line(ScreenEdge.Bottom, false, W, H, work) == 1032
            && under.Line == 48 && under.Monitor == new DipRect(0, 0, W, H - 48) && under.ToScreen(new DipRect(841, 0, 238, 32)) == new DipRect(841, 48, 238, 32)
            && EdgeFrame.For(ScreenEdge.Top, W, H, topBarWork).Line == 0);

        var leftBar = new DipRect(60, 0, 1860, 1032);
        double lineOffset = CollapsedMove.Offset(300, 60, 1920);
        var line = CollapsedGeometry.Resolve(new DeckSettings { LineOffsetX = lineOffset, LineLength = 56 }, CompactStyle.Line, new DipRect(0, 0, W, H), leftBar);
        var over = CollapsedGeometry.Resolve(new DeckSettings { LineTop = 4 }, CompactStyle.Line, new DipRect(0, 0, W, H), topBarWork, lineOverTaskbar: true);
        check("The line's range respects the taskbar unless over it, and its saved offset restores its drop position",
            CollapsedMove.AlongRange(CompactStyle.Line, ScreenEdge.Top, false, W, H, leftBar) == (60, 1920)
            && CollapsedMove.AlongRange(CompactStyle.Line, ScreenEdge.Left, false, W, H, leftBar) == (0, 1032)
            && CollapsedMove.AlongRange(CompactStyle.Line, ScreenEdge.Top, true, W, H, leftBar) == (0, 1920)
            && CollapsedMove.AlongRange(CompactStyle.Notch, ScreenEdge.Top, false, W, H, leftBar) == (0, 1920)
            && Math.Abs(line.Surface.X + line.Surface.Width / 2 - 300) < 1e-9 && over.Surface.Y == 4);

        var midX = CollapsedMove.Capsule(865, 300, 196, 32, W, H, work);
        var midY = CollapsedMove.Capsule(500, 506, 196, 32, W, H, work);
        var freeCap = CollapsedMove.Capsule(500, 600, 196, 32, W, H, work);
        check("The capsule snaps to work-area horizontal and vertical centers with guides, and follows freely elsewhere",
            midX.X == 862 && midX.GuideX == 960 && midX.GuideY is null
            && midY.Y == 500 && midY.GuideY == 516
            && freeCap.X == 500 && freeCap.Y == 600 && freeCap.GuideX is null && freeCap.GuideY is null);

        var topSnap = CollapsedMove.Capsule(700, 9, 196, 32, W, H, work);
        var aboveBar = CollapsedMove.Capsule(700, 1032 - 32 - 8, 196, 32, W, H, work);
        var overBar = CollapsedMove.Capsule(700, 2000, 196, 32, W, H, work);
        var leftEdge = CollapsedMove.Capsule(-40, 400, 196, 32, W, H, work);
        var rightEdge = CollapsedMove.Capsule(5000, 400, 196, 32, W, H, work);
        check("The capsule snaps clear of top, bottom taskbar, monitor bottom and work-area sides",
            topSnap.Y == CollapsedMove.Gap && topSnap.GuideY == 0 && topSnap.GuideX is null
            && aboveBar.Y == 1032 - 32 - CollapsedMove.Gap && aboveBar.GuideY == 1032
            && overBar.Y == H - 32 - CollapsedMove.Gap && overBar.GuideY == H
            && leftEdge.X == CollapsedMove.Gap && rightEdge.X == 1920 - 196 - CollapsedMove.Gap && leftEdge.GuideX is null);

        var topBar = new DipRect(0, 48, 1920, 1032);
        var upTop = CollapsedMove.Capsule(500, -50, 196, 32, W, H, topBar);
        var belowTop = CollapsedMove.Capsule(500, 50, 196, 32, W, H, topBar);
        var sideBars = new DipRect(60, 0, 1800, 1080);
        var farLeft = CollapsedMove.Capsule(-40, 400, 196, 32, W, H, sideBars);
        var farRight = CollapsedMove.Capsule(5000, 400, 196, 32, W, H, sideBars);
        var byLeftBar = CollapsedMove.Capsule(62, 400, 196, 32, W, H, sideBars);
        check("Over top or side taskbars the capsule snaps clear of monitor edges and taskbar inner edges",
            upTop.Y == CollapsedMove.Gap && upTop.GuideY == 0 && belowTop.Y == 48 + CollapsedMove.Gap && belowTop.GuideY == 48
            && CollapsedMove.Capsule(500, 20, 196, 32, W, H, topBar).Y == 20
            && farLeft.X == CollapsedMove.Gap && farRight.X == W - 196 - CollapsedMove.Gap && byLeftBar.X == 60 + CollapsedMove.Gap
            && CollapsedMove.Capsule(30, 400, 196, 32, W, H, sideBars).X == 30 && farLeft.GuideX is null);

        var (offsetX, top) = CollapsedMove.CapsulePlace(500, 600, 196, work);
        var placed = CollapsedGeometry.Resolve(new DeckSettings { CapsuleOffsetX = offsetX, CapsuleTop = top, CapsuleWidth = 196, CapsuleAutoWidth = false }, CompactStyle.Capsule, new DipRect(0, 0, W, H), work);
        bool dropsHold = placed.Surface.X == 500 && placed.Surface.Y == 600;
        foreach (var (dropX, dropY, area) in new[] { (700.0, 2000.0, work), (500.0, -50.0, topBar), (-40.0, 400.0, sideBars), (5000.0, 400.0, sideBars) })
        {
            var drop = CollapsedMove.Capsule(dropX, dropY, 196, 32, W, H, area);
            (offsetX, top) = CollapsedMove.CapsulePlace(drop.X, drop.Y, 196, area);
            placed = CollapsedGeometry.Resolve(new DeckSettings { CapsuleOffsetX = offsetX, CapsuleTop = top, CapsuleWidth = 196, CapsuleAutoWidth = false }, CompactStyle.Capsule, new DipRect(0, 0, W, H), area);
            dropsHold &= placed.Surface.X == drop.X && placed.Surface.Y == drop.Y;
        }
        check("Saved capsule offset and top restore its drop position everywhere, including over any taskbar", dropsHold);
    }
}
