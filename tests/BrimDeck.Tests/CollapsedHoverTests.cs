using BrimDeck.Core;

internal static class CollapsedHoverTests
{
    internal static void Run(Action<string, bool> check)
    {
        check("Capsule bridges to the edge up to 10 DIPs and senses only itself below that",
            CollapsedHover.HasBridge(CompactStyle.Capsule, new DipRect(0, 10, 196, 32), 0)
            && CollapsedHover.Zone(CompactStyle.Capsule, new DipRect(10, 10, 196, 32), 0) == new DipRect(10, 0, 196, 42)
            && !CollapsedHover.HasBridge(CompactStyle.Capsule, new DipRect(0, 10.5, 196, 32), 0)
            && CollapsedHover.Zone(CompactStyle.Capsule, new DipRect(10, 60, 300, 48), 0) == new DipRect(10, 60, 300, 48));

        check("Notch and indicator always bridge and follow surface position and size",
            CollapsedHover.HasBridge(CompactStyle.Notch, new DipRect(0, 80, 238, 32), 0)
            && CollapsedHover.HasBridge(CompactStyle.Line, new DipRect(0, 200, 56, 4), 48)
            && CollapsedHover.Zone(CompactStyle.Line, new DipRect(300, 30, 120, 6), 0) == new DipRect(292, 0, 136, 38)
            && CollapsedHover.Zone(CompactStyle.Notch, new DipRect(-40, 0, 400, 48), 0) == new DipRect(-40, 0, 400, 48)
            && CollapsedHover.Zone(CompactStyle.Capsule, new DipRect(900, 8, 500, 64), 0) == new DipRect(900, 0, 500, 72));

        var monitor = new DipRect(0, 0, 1920, 1080);
        var bottomTaskbar = new DipRect(0, 0, 1920, 1032);
        var topTaskbar = new DipRect(0, 48, 1920, 1032);
        DipRect Default(CompactStyle style, DipRect work) { var shape = CollapsedGeometry.Resolve(new DeckSettings(), style, monitor, work); return CollapsedHover.Zone(shape.Style, shape.Surface, work.Y); }
        check("Default shapes sense expected boxes and below a top taskbar the capsule bridges to the work area while notch stays at y=0",
            Default(CompactStyle.Notch, bottomTaskbar) == new DipRect(841, 0, 238, 32)
            && Default(CompactStyle.Capsule, bottomTaskbar) == new DipRect(862, 0, 196, 37)
            && Default(CompactStyle.Line, bottomTaskbar) == new DipRect(924, 0, 72, 10)
            && Default(CompactStyle.Capsule, topTaskbar) == new DipRect(862, 48, 196, 37) && Default(CompactStyle.Notch, topTaskbar).Y == 0);

        check("Capsule bridge threshold is measured from work area top; lowered capsules sense only themselves",
            CollapsedHover.HasBridge(CompactStyle.Capsule, new DipRect(0, 58, 196, 32), 48)
            && CollapsedHover.Zone(CompactStyle.Capsule, new DipRect(10, 58, 196, 32), 48) == new DipRect(10, 48, 196, 42)
            && !CollapsedHover.HasBridge(CompactStyle.Capsule, new DipRect(0, 58.5, 196, 32), 48)
            && CollapsedHover.Zone(CompactStyle.Capsule, new DipRect(862, 1000, 196, 32), 0) == new DipRect(862, 1000, 196, 32));

        (double, double)[] row = [(10, 30), (38, 140), (148, 200)];
        check("PartAt splits gaps halfway, extends ends past the surface, and splits overlapping neighbours halfway",
            CollapsedHover.PartAt(row, -50) == 0 && CollapsedHover.PartAt(row, 33.9) == 0 && CollapsedHover.PartAt(row, 34) == 1
            && CollapsedHover.PartAt(row, 143.9) == 1 && CollapsedHover.PartAt(row, 144) == 2 && CollapsedHover.PartAt(row, 900) == 2
            && CollapsedHover.PartAt([(0, 40), (36, 80)], 37) == 0 && CollapsedHover.PartAt([(0, 40), (36, 80)], 39) == 1);

        check("PartAt handles a single part everywhere and empty row as -1",
            CollapsedHover.PartAt([(50, 60)], -1) == 0 && CollapsedHover.PartAt([(50, 60)], 1000) == 0 && CollapsedHover.PartAt([], 10) == -1);
    }
}
