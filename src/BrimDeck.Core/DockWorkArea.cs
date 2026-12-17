namespace BrimDeck.Core;

// A rectangle in physical pixels, as Windows' window and work-area calls speak.
public readonly record struct PxRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;
    public int Height => Bottom - Top;
}

// The dock as a Windows app bar (PixelPerch's appbar.rs and workarea.rs): Windows keeps the strip along the
// screen's bottom edge out of the work area itself, so maximised and snapped windows stop at the dock's top edge
// instead of running underneath it. The rules are kept here, free of Win32, so they can be tested.
public static class DockWorkArea
{
    // The most a maximised or snapped window's frame hangs over the work area (physical pixels).
    public const int FramePx = 24;

    // The strip Windows should hold for a dock: the monitor's full width along its bottom edge, as thick as the dock
    // plus the gap on both sides (geometry::reserve_rect: bar_rect(thick + 2 * gap)).
    public static PxRect Strip(PxRect monitor, double thicknessDip, double gapDip, double scale)
    {
        int height = (int)Math.Round((Math.Max(0, thicknessDip) + 2 * Math.Max(0, gapDip)) * Math.Max(0, scale));
        height = Math.Clamp(height, 0, Math.Max(0, monitor.Height));
        return new PxRect(monitor.Left, monitor.Bottom - height, monitor.Right, monitor.Bottom);
    }

    // The work area with the bottom strip taken out, when the work area still reaches into it; null when it is
    // already above the strip or the strip is not a bottom bar of this monitor.
    public static PxRect? Taken(PxRect work, PxRect monitor, PxRect strip)
    {
        if (!IsBottomBar(monitor, strip)) return null;
        var next = work with { Bottom = Math.Min(work.Bottom, strip.Top) };
        return next == work ? null : next;
    }

    // The work area with the bottom strip given back (the dock hides or leaves), down to the monitor's bottom edge;
    // null when it already reaches there.
    public static PxRect? Reclaimed(PxRect work, PxRect monitor, PxRect strip)
    {
        if (!IsBottomBar(monitor, strip)) return null;
        if (work.Bottom != strip.Top) return null;
        var next = work with { Bottom = monitor.Bottom };
        return next == work ? null : next;
    }

    // Where a maximised or snapped window at `window` goes when the work area turns from `oldWork` into `newWork`:
    // its edges that lay on the old work area's follow (a maximised window's lie a frame's width outside it). Null
    // when none move.
    public static PxRect? Followed(PxRect window, PxRect oldWork, PxRect newWork)
    {
        static int Edge(int at, int was, int now) => Math.Abs(at - was) <= FramePx ? at + now - was : at;
        var moved = new PxRect(
            Edge(window.Left, oldWork.Left, newWork.Left), Edge(window.Top, oldWork.Top, newWork.Top),
            Edge(window.Right, oldWork.Right, newWork.Right), Edge(window.Bottom, oldWork.Bottom, newWork.Bottom));
        return moved == window ? null : moved;
    }

    private static bool IsBottomBar(PxRect monitor, PxRect strip) =>
        strip.Width > 0 && strip.Height > 0 && strip.Width >= strip.Height
        && strip.Left >= monitor.Left && strip.Top >= monitor.Top && strip.Right <= monitor.Right && strip.Bottom == monitor.Bottom;
}