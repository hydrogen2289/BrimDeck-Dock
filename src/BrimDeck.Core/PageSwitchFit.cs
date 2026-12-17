namespace BrimDeck.Core;

// The open panel's page switch fitted to the room left of the clock. All the pages show while they fit; otherwise the switch is a
// window of whole slots onto the row of pages, with the chosen page in the middle slot.
public static class PageSwitchFit
{
    // The switch's width with this many buttons: the padding on both sides and the gap between buttons.
    public static double Width(int buttons, double button, double padding, double gap = 1)
        => padding + buttons * button + Math.Max(0, buttons - 1) * gap;

    // A width in DIPs that lays out as whole device pixels, as layout rounding draws it: rounded, or rounded down so that what
    // fitted in a room still fits. Layout rounding turns a 1 DIP gap into 2 pixels at 150%, so a window measured with 1 DIP gaps
    // was narrower than the row it shows and cut off the right edge of its last button.
    public static double Snap(double dips, double pixelsPerDip, bool down = false)
    {
        if (!(pixelsPerDip > 0) || !double.IsFinite(dips)) return dips;
        double pixels = dips * pixelsPerDip;
        return (down ? Math.Floor(pixels + 1e-6) : Math.Round(pixels, MidpointRounding.ToEven)) / pixelsPerDip;
    }

    // The width of each page button: the usual one while every page fits with it. A room a little too small for that narrows all
    // the buttons alike, by whole DIPs and no further than narrowest, so that every page still stands in the switch: one page more
    // (the weather page was the eighth) does not hide pages on a panel that had room for the others. Only when the narrowest
    // buttons do not fit either do the buttons keep the usual width and the switch show as many of them as fit (Slots).
    public static double ButtonWidth(int pages, double room, double button, double narrowest, double padding, double gap = 1)
    {
        if (pages <= 0 || Width(pages, button, padding, gap) <= room) return button;
        double fitting = Math.Floor((room - padding - (pages - 1) * gap) / pages);
        return fitting >= narrowest ? Math.Min(button, fitting) : button;
    }

    // The number of slots the switch shows: every page while they fit in room, otherwise the whole buttons that fit, at least one.
    public static int Slots(int pages, double room, double button, double padding, double gap = 1)
    {
        if (pages <= 0) return 0;
        if (Width(pages, button, padding, gap) <= room) return pages;
        return Math.Clamp((int)Math.Floor((room - padding + gap) / (button + gap)), 1, pages);
    }

    // The first page in the window: the chosen page in the middle slot (left of the middle for an even count), unless that would
    // leave a slot empty at either end; then the row stands against that end.
    public static int Start(int pages, int slots, int chosen)
        => slots <= 0 || slots >= pages ? 0 : Math.Clamp(chosen - (slots - 1) / 2, 0, pages - slots);

    // The first page in the window once the page at index must be seen (a button the keyboard moved to): the window moves no
    // further than it has to.
    public static int Reveal(int start, int slots, int index)
        => index < start ? index : index >= start + slots ? index - slots + 1 : start;
}
