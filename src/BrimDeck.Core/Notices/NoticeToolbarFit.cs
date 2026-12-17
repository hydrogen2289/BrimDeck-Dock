namespace BrimDeck.Core.Notices;

// How the notices page's source filter shows in the header: as words, as icons (only "全部" stays a word), or not at all.
public enum NoticeFilterForm { None, Text, Icons }

// The notices page's part of the header, right of the clock: [filter] [magnifier] [gear], the clock always in the middle of the
// panel and never covered. The filter takes the room between the clock (and a gap) and the magnifier: as words while they fit, as
// icons otherwise. The open search box covers the filter and the magnifier, its right edge where the magnifier's was, and is as
// wide as that room allows, up to BoxMost. All in DIPs; x is measured from the panel's left edge.
public static class NoticeToolbarFit
{
    // The track's padding (both sides), a word's padding (both sides), "全部"'s padding in the icon form, an icon button, the gap
    // between icon buttons; the gaps beside the clock, between the filter and the magnifier, and between the magnifier and the gear.
    public const double TrackPadding = 4, WordPadding = 16, AllPadding = 12, IconWidth = 26, IconGap = 1, ClockGap = 8, FilterGap = 2, GearGap = 4;
    public const double SearchButton = 28, BoxMost = 240;

    public readonly record struct Plan(NoticeFilterForm Form, double FilterWidth, double BoxWidth);

    // The filter's width as words, each word as wide as it is: words holds the width of each label, "全部" first.
    public static double TextWidth(IReadOnlyList<double> words) => TrackPadding + words.Sum(width => width + WordPadding);

    // The filter's width as icons: "全部" as a word, then one icon button for each other choice.
    public static double IconsWidth(double all, int icons) => TrackPadding + all + AllPadding + icons * (IconWidth + IconGap);

    // panel: the panel's width; clock: the clock's text width; gearLeft: the settings button's left edge; words: the width of each
    // label of the filter ("全部" first), empty when the filter is not shown.
    public static Plan Fit(double panel, double clock, double gearLeft, IReadOnlyList<double> words)
    {
        double clockRight = (panel + clock) / 2 + ClockGap;
        double boxRight = gearLeft - GearGap;
        double box = Math.Max(0, Math.Min(BoxMost, boxRight - clockRight));
        if (words.Count == 0) return new(NoticeFilterForm.None, 0, box);
        double room = boxRight - SearchButton - FilterGap - clockRight;
        double text = TextWidth(words);
        if (text <= room) return new(NoticeFilterForm.Text, text, box);
        double icons = IconsWidth(words[0], words.Count - 1);
        return icons <= room ? new(NoticeFilterForm.Icons, icons, box) : new(NoticeFilterForm.None, 0, box);
    }
}
