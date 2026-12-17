using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using BrimDeck.Core;

namespace BrimDeck;

// The date beside the clock (DeckSettings.ClockDate); none when it is off.
internal readonly record struct ClockDate(ClockDatePosition Position, ClockDateFormat Format, ClockWeekday Weekday)
{
    public static ClockDate? Of(DeckSettings settings) => settings.ClockDate ? new(settings.ClockDatePosition, settings.ClockDateFormat, settings.ClockWeekday) : null;
}

// The time on the collapsed notch or capsule, with the date when it is on. Each digit takes the advance of the widest digit and
// the hour always has room for two, so the face keeps one width through the day and nothing beside it moves when the minute changes.
internal sealed class ClockFace : FrameworkElement
{
    public const double FaceHeight = 24;
    public static readonly Color White = Color.FromRgb(0xF5, 0xF5, 0xF7);
    private static readonly FontFamily Orbitron = Bundled("Orbitron"), InstrumentSerif = Bundled("Instrument Serif"), Unbounded = Bundled("Unbounded"), BebasNeue = Bundled("Bebas Neue"), Fredoka = Bundled("Fredoka");
    private static FontFamily Bundled(string name) => Fonts.Bundled(name);
    // The plain styles are set in the panel's font (the user's own when one is chosen); the styles with their own face keep it.
    private static Typeface Plain => Fonts.Face(UiFontRole.Panel);
    private static Typeface Bold => Fonts.Face(UiFontRole.Panel, FontWeights.SemiBold);
    private static Typeface Face(FontFamily family, FontWeight? weight = null, bool italic = false)
        => new(family, italic ? FontStyles.Italic : FontStyles.Normal, weight ?? FontWeights.Normal, FontStretches.Normal);

    // The date is dimmer than the time. Beside the time its digits are this much of the time's height and centred on the time's;
    // on a line of its own the time is at most TwoLineTime tall and the date TwoLineDate, TwoLineGap apart (heights of the digits' ink).
    private const double DateOpacity = .62, BesideRatio = .76, BesideGap = 6, TwoLineTime = 10, TwoLineDate = 6.6, TwoLineGap = 3.5;

    private readonly ClockStyle _style;
    private readonly bool _h24, _seconds;
    private readonly Color[] _colors;
    private readonly ClockDate? _date;
    private DateTime _time;
    private double? _reserved;
    // The font and the device pixels the reserved width was measured in: another font or scale measures it again.
    private int _reservedFont = -1;
    private double _reservedDevice;
    // The collapsed row's height scale. The face is laid out at 1 and its outlines are drawn scaled: every glyph is filled as
    // geometry, so a scaled outline is the same as one built at the larger size.
    private readonly double _scale;
    private readonly bool _plain;
    // Where the face is painted and how wide: a drawn glyph takes the gradient's color where it stands (GlyphBrush).
    private double _paintStart, _paintWidth = 1;

    // One color fills the face; more are spread evenly across it from left to right.
    // look: the look of the panel it is drawn on (MainWindow.Look); the main look by default.
    public ClockFace(ClockStyle style, bool h24, bool seconds, Color[] colors, DateTime time, double scale = 1, PanelLook? look = null, ClockDate? date = null)
    {
        var Look = look ?? PanelTheme.Main;
        _style = style; _h24 = h24; _seconds = seconds; _colors = colors.Length > 0 ? colors : [ThemeWhite(Look)]; _time = time; _date = date;
        _scale = CompactMusicLayout.SafeScale(scale);
        Height = FaceHeight * _scale; IsHitTestVisible = false;
        // Under high contrast nothing is dimmed or glows (ClockColors.Glows).
        _plain = Look.HighContrast;
        if (!ClockColors.Glows(style, _plain)) return;
        var glow = _colors[_colors.Length / 2];
        // A glow lights up a dark surface; on a light one it only smears the digits, so it stays a faint halo there.
        bool dark = Look.Current.IsDark;
        if (style == ClockStyle.Neon) Effect = new DropShadowEffect { Color = glow, ShadowDepth = 0, BlurRadius = (dark ? 9 : 4) * _scale, Opacity = dark ? .85 : .3 };
        else if (style == ClockStyle.Segment) Effect = new DropShadowEffect { Color = glow, ShadowDepth = 0, BlurRadius = (dark ? 5 : 3) * _scale, Opacity = dark ? .6 : .2 };
    }

    public static string Title(ClockStyle style) => style switch
    {
        ClockStyle.Digits => Loc.T("叠放", "Stacked digits"), ClockStyle.Dots => Loc.T("点阵", "Dot matrix"),
        ClockStyle.Segment => Loc.T("数码管", "Seven segment"), ClockStyle.Neon => Loc.T("霓虹", "Neon"), ClockStyle.Serif => Loc.T("衬线", "Serif"),
        ClockStyle.Wide => Loc.T("宽体", "Wide"), ClockStyle.Condensed => Loc.T("窄体", "Condensed"), ClockStyle.Pixel => Loc.T("像素", "Pixel"),
        ClockStyle.Rounded => Loc.T("圆润", "Rounded"), _ => Loc.T("简约", "Simple")
    };
    // The cover color is used when a song with a cover is playing; otherwise the clock takes the theme's clock color, which
    // "white" stands for. Every color is drawn as the theme can read it on its surface (see Look.Readable). Under high
    // contrast it is always the theme's clock color, the system's window text (ClockColors.Shown).
    public static Color[] Palette(DeckSettings settings, Color? cover, PanelLook? look = null)
    {
        var Look = look ?? PanelTheme.Main;
        return (ClockColors.Shown(settings.ClockColor, Look.HighContrast) switch
        {
            ClockColor.Gradient => settings.ClockGradient.Select(Parse).ToArray(),
            ClockColor.Custom => [Parse(settings.ClockCustomColor)],
            ClockColor.Cover => [cover ?? ThemeWhite(Look)],
            var preset => [Preset(preset, Look)]
        }).Select(color => Look.Readable(color, PanelThemes.TextContrast)).ToArray();
    }
    private static Color ThemeWhite(PanelLook look) => look.ColorOf("clock");
    // Amber, cyan, pink and lime are the panel theme's own versions of those colors; "white" is the theme's clock color.
    public static Color Preset(ClockColor color, PanelLook? look = null) => PanelTheme.ToColor((look ?? PanelTheme.Main).Current.ClockPreset(color));
    public static Color Parse(string color) => (Color)ColorConverter.ConvertFromString(color);
    // A swatch for colors at evenly spaced stops; the diagonal shows every stop on a round swatch.
    public static Brush Fill(IReadOnlyList<Color> colors, bool diagonal = true)
    {
        if (colors.Count == 1) return new SolidColorBrush(colors[0]);
        var stops = new GradientStopCollection(colors.Select((color, i) => new GradientStop(color, (double)i / (colors.Count - 1))));
        return new LinearGradientBrush(stops, new Point(0, 0), diagonal ? new Point(1, 1) : new Point(1, 0));
    }

    public DateTime Time
    {
        get => _time;
        set { if (value == _time) return; _time = value; InvalidateVisual(); }
    }
    // The widest the face gets on any day: a two-digit hour, month and day, every weekday, morning and afternoon, and every
    // month name when the date spells it. Every digit takes the same width, so the seconds and the year need no sample of their own.
    // In DIPs at the face's scale. A scaled face is rounded up to a whole DIP so the regions beside it stay on whole DIPs;
    // the default face keeps its measured width, as in the settings preview.
    public double ReservedWidth => _scale == 1 ? UnitReserved : Math.Ceiling(UnitReserved * _scale - .001);
    private double UnitReserved
    {
        get
        {
            if (_reserved is null || _reservedFont != Fonts.Version || _reservedDevice != Device)
            {
                _reservedFont = Fonts.Version; _reservedDevice = Device;
                // Every face with the same look takes the same width: measuring it lays out every sample day (in English, every
                // month too), so it is done once for all of them (the style cards, the notch and the capsule).
                var key = (_style, _h24, _seconds, _date, Loc.IsEnglish, Fonts.Version, Device);
                if (!Reserved.TryGetValue(key, out var width)) { if (Reserved.Count > 256) Reserved.Clear(); Reserved[key] = width = MeasureReserved(); }
                _reserved = width;
            }
            return _reserved.Value;
        }
    }
    private static readonly Dictionary<(ClockStyle, bool, bool, ClockDate?, bool, int, double), double> Reserved = [];
    // The face is the time and the date side by side or one over the other, so it is widest with the widest time and the widest
    // date: each is found on its own (a width grows with the size it is set at), and the face is laid out once with both.
    private double Mid => CompactLine.Middle(FaceHeight * _scale, PixelsPerDip) / _scale;

    private double MeasureReserved()
    {
        double middle = Mid;
        var widest = new[] { 10, 22 }.Select(hour => new DateTime(2025, 12, 22, hour, 0, 0)).MaxBy(time => TimeLine(null, time, 0, Brushes.White, 1, middle));
        if (_date is not { } date) return Layout(null, widest, 0, Brushes.White);
        bool months = Loc.IsEnglish && date.Format is ClockDateFormat.MonthDayWords or ClockDateFormat.YearWords;
        int[] shown = months ? [.. Enumerable.Range(1, 12)] : [12];
        var text = shown.SelectMany(month => Enumerable.Range(22, 7).Select(day => DateText(new DateTime(2025, month, day), date)))
            .Distinct().MaxBy(text => DateLine(null, text, 0, Brushes.White, 10, middle))!;
        return Layout(null, widest, 0, Brushes.White, text);
    }

    // The date as the face writes it. The styles with a display face of their own (ChineseFonts) write the weekday in its Latin
    // letters in Chinese too (WED), so it is set in that face with the digits instead of in a Chinese face beside them.
    private string DateText(DateTime day, ClockDate date)
    {
        if (Loc.IsEnglish || date.Weekday == ClockWeekday.Hidden || !ChineseFonts.ContainsKey(_style)) return ClockDates.Text(day, date.Format, date.Weekday, Loc.IsEnglish);
        string text = ClockDates.Text(day, date.Format, ClockWeekday.Hidden, false), name = day.ToString("ddd", CultureInfo.InvariantCulture).ToUpperInvariant();
        return date.Weekday == ClockWeekday.Before ? name + " " + text : text + " " + name;
    }

    protected override Size MeasureOverride(Size availableSize) => new(ReservedWidth, FaceHeight * _scale);

    // The face's midline, in the units of the unscaled face: the middle of its height on a whole device pixel (CompactLine.Middle),
    // which the row puts on its own midline (CompactLine.Top). The time and the date are centred on it exactly: their outlines are
    // filled where they fall. The face used to centre them on the exact half of its height and stand on the whole pixel nearest
    // the row's midline, which left them up to half a pixel off it.

    protected override void OnRender(DrawingContext dc)
    {
        double width = Layout(null, _time, 0, Brushes.White), scale = PixelsPerDip;
        // The start is a whole device pixel after scaling, as at the default size.
        double x = Math.Round((ReservedWidth - width * _scale) / 2 * scale) / scale / _scale;
        _paintStart = x; _paintWidth = Math.Max(1, width);
        Brush paint = Fill(_colors);
        if (paint is LinearGradientBrush gradient) { gradient.MappingMode = BrushMappingMode.Absolute; gradient.StartPoint = new Point(x, 0); gradient.EndPoint = new Point(x + width, 0); }
        paint.Freeze();
        if (_scale != 1) dc.PushTransform(new ScaleTransform(_scale, _scale));
        Layout(dc, _time, x, paint);
        if (_scale != 1) dc.Pop();
    }

    // Device pixels per DIP of the unscaled face.
    private double Device => _scale * PixelsPerDip;

    // The scale of the window the face is shown in. The row measures the face before it is put in the window, where it would
    // read the system's scale: on a screen at another scale the pixel blocks came out another size than measured, and the date
    // stood past the face's left edge.
    public double? Dpi { get; init; }
    private double PixelsPerDip => VisualTreeHelper.GetParent(this) is null && Dpi is { } dpi ? dpi : VisualTreeHelper.GetDpi(this).PixelsPerDip;
    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi) { base.OnDpiChanged(oldDpi, newDpi); InvalidateMeasure(); InvalidateVisual(); }

    // Draws the face from x when dc is set; returns the width either way. dateText: the date shown, the time's own by default.
    private double Layout(DrawingContext? dc, DateTime time, double x, Brush paint, string? dateText = null)
    {
        double middle = Mid;
        if (_date is not { } date) return TimeLine(dc, time, x, paint, 1, middle);
        string text = dateText ?? DateText(time, date);
        // The stacked digits are two lines already, so the date stands beside them: before them for above, after them for below.
        var position = _style != ClockStyle.Digits ? date.Position : date.Position switch
        {
            ClockDatePosition.Above => ClockDatePosition.Left, ClockDatePosition.Below => ClockDatePosition.Right, var beside => beside
        };
        double device = Device, full = TimeInk(device);
        if (position is ClockDatePosition.Left or ClockDatePosition.Right)
        {
            // The pixel date is whole blocks of whole device pixels, at least one.
            double ink = _style switch
            {
                ClockStyle.Pixel => 7 * Math.Max(1, Math.Floor(full / 7 * device * BesideRatio)) / device,
                ClockStyle.Digits => full,
                _ => full * BesideRatio
            };
            // The date's digits are centred top to bottom on the time's.
            double dateMiddle = middle;
            double timeWidth = TimeLine(null, time, 0, paint, 1, middle), dateWidth = DateLine(null, text, 0, paint, ink, dateMiddle);
            if (position == ClockDatePosition.Left)
            {
                DateLine(dc, text, x, paint, ink, dateMiddle);
                TimeLine(dc, time, x + dateWidth + BesideGap, paint, 1, middle);
            }
            else
            {
                TimeLine(dc, time, x, paint, 1, middle);
                DateLine(dc, text, x + timeWidth + BesideGap, paint, ink, dateMiddle);
            }
            return timeWidth + BesideGap + dateWidth;
        }
        // Two lines, each centred on the wider.
        double k, timeInk, dateInk, gap;
        if (_style == ClockStyle.Pixel)
        {
            var (blocks, dateBlocks, gapPixels) = PixelLines(device);
            k = blocks / device / 2; timeInk = 7 * blocks / device; dateInk = 7 * dateBlocks / device; gap = gapPixels / device;
        }
        else
        {
            // Dots smaller than about 1 DIP blur together and thin segments break up, so the drawn dates are a little larger.
            k = Math.Min(1, TwoLineTime / full); timeInk = full * k; dateInk = _style switch { ClockStyle.Dots => 7.5, ClockStyle.Segment => 7.2, _ => TwoLineDate }; gap = TwoLineGap;
        }
        double top = middle - (timeInk + gap + dateInk) / 2;
        bool above = position == ClockDatePosition.Above;
        double timeMiddle = above ? top + dateInk + gap + timeInk / 2 : top + timeInk / 2;
        double dateMiddle2 = above ? top + dateInk / 2 : top + timeInk + gap + dateInk / 2;
        double timeWide = TimeLine(null, time, 0, paint, k, timeMiddle), dateWide = DateLine(null, text, 0, paint, dateInk, dateMiddle2);
        // The two lines are centred together by their ink, from the top of the higher to the foot of the lower: a date with Chinese
        // in it or a weekday reaches past its digits, and the lines spaced by the digits alone stood up to half a pixel off.
        double timeReal = _style is ClockStyle.Dots or ClockStyle.Pixel or ClockStyle.Segment ? timeInk : DigitsInk(MainRun("0", k)).Height, dateReal = Math.Max(dateInk, _dateExtent);
        double upper = Math.Min(timeMiddle - timeReal / 2, dateMiddle2 - dateReal / 2), lower = Math.Max(timeMiddle + timeReal / 2, dateMiddle2 + dateReal / 2);
        double shift = middle - (upper + lower) / 2;
        timeMiddle += shift; dateMiddle2 += shift;
        double width = Math.Max(timeWide, dateWide);
        TimeLine(dc, time, x + (width - timeWide) / 2, paint, k, timeMiddle);
        DateLine(dc, text, x + (width - dateWide) / 2, paint, dateInk, dateMiddle2);
        return width;
    }

    // The pixel clock on two lines, in device pixels: the time's block, the date's block and the space between them. The time keeps
    // its block when the lines fit the face's height, the date about 0.6 of it; a block too large for that height steps down.
    private static (int Time, int Date, int Gap) PixelLines(double device)
    {
        double room = FaceHeight * device;
        int gap = (int)Math.Max(2, Math.Round(2.5 * device, MidpointRounding.AwayFromZero));
        for (int time = (int)Math.Round(PixelStairs.Step(2, device) * device); time > 1; time--)
            for (int date = Math.Max(1, (int)Math.Round(time * .62)); date >= 1; date--)
                if (7 * (time + date) + gap <= room) return (time, date, gap);
        return (1, 1, gap);
    }

    // The height of the time's digits at its full size.
    private double TimeInk(double device) => _style switch
    {
        ClockStyle.Dots => 6 * 2 + 1.7,
        ClockStyle.Segment => SegmentHeight,
        ClockStyle.Pixel => 7 * PixelStairs.Step(2, device),
        ClockStyle.Digits => Ink(new Run("0", Bold, 11)).Height,
        _ => Ink(MainRun("0", 1)).Height
    };

    // The time at k of its size, its digits centred on middle; returns its width.
    private double TimeLine(DrawingContext? dc, DateTime time, double x, Brush paint, double k, double middle)
    {
        string hour = _h24 ? time.ToString("HH", CultureInfo.InvariantCulture) : (time.Hour % 12 == 0 ? 12 : time.Hour % 12).ToString(CultureInfo.InvariantCulture);
        string minute = time.ToString("mm", CultureInfo.InvariantCulture), secs = time.ToString("ss", CultureInfo.InvariantCulture);
        string clock = hour + ":" + minute + (_seconds ? ":" + secs : "");
        // Both languages mark the 12-hour clock with AM or PM after the time.
        string? period = _h24 ? null : time.Hour < 12 ? "AM" : "PM";
        switch (_style)
        {
            case ClockStyle.Dots: return Note(dc, clock, null, 12 * k, middle, x, Dots(dc, clock, x, 2 * k, middle), ink: (6 * 2 + 1.7) * k);
            case ClockStyle.Pixel: return Note(dc, clock, null, 12 * k, middle, x, Blocks(dc, clock, x, PixelStairs.Step(2 * k, Device), middle), ink: 7 * PixelStairs.Step(2 * k, Device));
            case ClockStyle.Segment: return Note(dc, clock, null, 12 * k, middle, x, Segments(dc, clock, x, k, middle), ink: SegmentHeight * k);
            case ClockStyle.Digits:
            {
                // Hours over minutes, both as two digits, the minutes dimmer; the seconds, smaller still, follow at the middle.
                var hours = new Run(hour.PadLeft(2, '0'), Bold, 11 * k, -.02);
                var minutes = hours with { Text = minute, Opacity = .55 };
                double width = Math.Max(RunWidth(hours), RunWidth(minutes));
                Draw(dc, x + (width - RunWidth(hours)) / 2, Baseline(hours, middle - 5.75 * k), paint, hours);
                Draw(dc, x + (width - RunWidth(minutes)) / 2, Baseline(minutes, middle + 5.75 * k), paint, minutes);
                // The two lines stand about the midline, one as far above it as the other below.
                Note(dc, hours.Text, hours.Face, hours.Size, middle - 5.75 * k, x, width);
                Note(dc, minutes.Text, minutes.Face, minutes.Size, middle + 5.75 * k, x, width);
                if (!_seconds) return width;
                var seconds = new Run(secs, Bold, 8.5 * k, Opacity: .55);
                double after = x + width + 2.5 * k;
                return Note(dc, secs, seconds.Face, seconds.Size, middle, after, Draw(dc, after, Baseline(seconds, middle), paint, seconds) - after) + after - x;
            }
            default:
            {
                var main = MainRun(clock, k);
                Run? label = period is null ? null : _style switch
                {
                    ClockStyle.Neon => new Run(period, Face(Orbitron, FontWeights.SemiBold), 8 * k, .04, Cells: false),
                    ClockStyle.Rounded => new Run(period, Face(Fredoka, FontWeights.SemiBold), 8.5 * k, .03, Opacity: .8, Cells: false),
                    ClockStyle.Minimal => new Run(period, Plain, 10 * k, Opacity: .62, Cells: false),
                    _ => new Run(period, Plain, 10 * k, Opacity: .7, Cells: false)
                };
                double start = x;
                x = Draw(dc, x, Baseline(main, middle), paint, main);
                Note(dc, clock, main.Face, main.Size, middle, start, x - start);
                // AM or PM is centred on the midline by its capitals, as the row's other words are (CompactText), not set on the
                // digits' baseline, where the smaller letters stood low.
                if (label is { } after)
                {
                    double at = x + 3 * k;
                    x = Draw(dc, at, ClockBaseline(after, InkKind.Letters, middle), paint, after);
                    Note(dc, after.Text, after.Face, after.Size, middle, at, x - at, InkKind.Letters);
                }
                return x - start;
            }
        }
    }
    private Run MainRun(string clock, double k) => _style switch
    {
        ClockStyle.Neon => new Run(clock, Face(Orbitron, FontWeights.SemiBold), 11.5 * k, .06),
        ClockStyle.Serif => new Run(clock, Face(InstrumentSerif, italic: true), 19 * k, .01),
        ClockStyle.Wide => new Run(clock, Face(Unbounded, FontWeights.SemiBold), 11.5 * k, .01),
        ClockStyle.Condensed => new Run(clock, Face(BebasNeue), 19 * k, .05),
        // Fredoka SemiBold, round and soft. Its digits are 0.72 em tall like Orbitron's, so it takes the neon clock's size.
        ClockStyle.Rounded => new Run(clock, Face(Fredoka, FontWeights.SemiBold), 11.5 * k, .02),
        _ => new Run(clock, Bold, 12.5 * k)
    };

    // The date in the clock's style, its digits ink tall and centred on middle; returns its width. The styles set in a font set the
    // date in it, with any character the font lacks (年, 月, 日; the plain styles' Chinese weekday) in a Chinese face of the same kind
    // (ChineseFonts), or the panel's font for the plain styles. The drawn styles draw its digits, slashes and dashes as they draw the
    // time's, and set the rest in the panel's font.
    //
    // Date letters retain their own brush opacity when the clock dims them.
    private double DateLine(DrawingContext? dc, string text, double x, Brush paint, double ink, double middle)
    {
        bool dim = dc is not null && !_plain;
        Brush letters = paint;
        if (dim) { letters = paint.Clone(); letters.Opacity = DateOpacity; letters.Freeze(); }
        bool drawn = _style is ClockStyle.Dots or ClockStyle.Pixel or ClockStyle.Segment;
        var (face, spacing) = DateFace();
        _dateExtent = ink;
        // A space is half the digits' height in every face (a serif's own is a hairline). Characters the date's face lacks are set in
        // the panel's font a little smaller, so they look no taller than the digits beside them.
        double start = x, pad = drawn ? ink * .15 : 0, space = ink * .5, other = drawn ? .8 : face.Equals(Plain) ? 1 : .88;
        int i = 0;
        while (i < text.Length)
        {
            if (text[i] == ' ') { x += space; i++; continue; }
            bool glyphs = drawn && Drawable(text[i]), own = !drawn && text[i] < 0x80;
            int end = i + 1;
            while (end < text.Length && text[end] != ' ' && (drawn ? Drawable(text[end]) == glyphs : text[end] < 0x80 == own)) end++;
            string part = text[i..end];
            if (glyphs)
            {
                if (i > 0 && text[i - 1] != ' ') x += pad;
                // A date that starts with a digit lit only on its right (a seven-segment 1) starts where a 0 would show its ink, so it
                // stands as far from the time as any other date.
                if (i == 0) x -= DrawnLead(part[0], ink) - DrawnLead('0', ink);
                if (dim) dc!.PushOpacity(DateOpacity);
                x += Note(dc, part, null, ink, middle, x, ink: ink, width: _style switch
                {
                    ClockStyle.Dots => Dots(dc, part, x, ink / 6.85, middle),
                    ClockStyle.Pixel => Blocks(dc, part, x, ink / 7, middle),
                    _ => Segments(dc, part, x, ink / SegmentHeight, middle)
                });
                if (dim) dc!.Pop();
                if (end < text.Length && text[end] != ' ') x += pad;
            }
            else
            {
                // Chinese in a face of the same kind as the clock's (ChineseFace), its characters as tall as the digits; the panel's
                // font where the style has none of its own.
                var run = own ? new Run(part, face, ink / InkPerEm(face), spacing)
                    : ChineseFace() is { } chinese ? new Run(part, chinese, ink / InkPerEm(chinese, "日"), Cells: false)
                    : new Run(part, Plain, ink / InkPerEm(Plain) * other, Cells: false);
                // Place the measured ink on the closest whole-pixel baseline.
                double baseline = CompactText.PlaceClockText(run.Face, run.Size * _scale, CompactText.Kind(part), middle * _scale, PixelsPerDip);
                var kind = CompactText.Kind(part);
                _dateExtent = Math.Max(_dateExtent, kind == InkKind.Digits ? DigitsInk(run).Height : CompactText.InkHeight(run.Face, run.Size, kind));
                // As for the drawn digits: a narrow first digit (a 1 in its digit's cell) starts where a 0's ink would.
                if (i == 0 && own && char.IsAsciiDigit(part[0])) x -= FontLead(part[0], run) - FontLead('0', run);
                double from = x;
                x = Draw(dc, x, baseline / _scale, letters, run);
                Note(dc, part, run.Face, run.Size, middle, from, x - from, CompactText.Kind(part));
            }
            i = end;
        }
        return x - start;
    }
    private static bool Drawable(char ch) => char.IsAsciiDigit(ch) || ch is '/' or '-';
    // How tall the ink of the date last laid out is (DateLine): its digits', or a character's that reaches past them.
    private double _dateExtent;

    // Says what was drawn, on which line, for the check of the row's line (CompactText.Record), in the element's own coordinates;
    // returns the width. face: null for glyphs drawn here (dots, pixels, segments), which are centred by their own pattern; text in
    // a font is filled as its outline unless the date's letters stand as text (outline false).
    // ink: the height of its ink, which a font's digits give by themselves.
    private double Note(DrawingContext? dc, string text, Typeface? face, double size, double middle, double x, double width, InkKind kind = InkKind.Digits, bool outline = false, double ink = 0)
    {
        if (dc is not null && CompactText.Drawn is not null)
        {
            if (ink <= 0 && face is { } font) ink = kind == InkKind.Digits ? DigitsInk(new Run(text, font, size)).Height : CompactText.InkHeight(font, size, kind);
            CompactText.Record(new CompactText.Piece(this, text, face, size * _scale, kind, middle * _scale, x * _scale, width * _scale, outline, ink * _scale));
        }
        return width;
    }

    // How far a digit's ink starts into its place in the date: in a drawn style, from its pattern; in a font, from its outline, set in
    // a cell as wide as the widest digit.
    private double DrawnLead(char ch, double ink)
    {
        if (!char.IsAsciiDigit(ch)) return 0;
        if (_style == ClockStyle.Segment) return SegmentMap[ch - '0'].Min(key => Segments7[key].X) * ink / SegmentHeight;
        var rows = DotFont[ch];
        int column = rows.Min(row => row.IndexOf('1') is var at and >= 0 ? at : row.Length);
        return column * (_style == ClockStyle.Dots ? ink / 6.85 : ink / 7);
    }
    private double FontLead(char ch, Run run)
    {
        var text = Text(ch.ToString(), run, Brushes.White);
        double advance = text.WidthIncludingTrailingWhitespace, cell = run.Cells ? DigitCell(run) : advance;
        return (cell - advance) / 2 + text.BuildGeometry(new Point()).Bounds.Left;
    }
    // The Chinese left in the date (年, 月, 日) for each style with a display face of its own, in a Windows face of the same kind:
    // a brush script beside the italic serif, a rounded face beside the rounded clock, and bold sans beside the condensed, wide and
    // neon faces. Bold where the clock's face is heavy. A Windows without the face (its Chinese fonts not installed) uses Microsoft
    // YaHei UI in its place.
    private static readonly Dictionary<ClockStyle, (string Family, bool Bold)> ChineseFonts = new()
    {
        [ClockStyle.Serif] = ("KaiTi", false), [ClockStyle.Rounded] = ("YouYuan", true), [ClockStyle.Condensed] = ("Microsoft YaHei UI", true),
        [ClockStyle.Wide] = ("Microsoft YaHei UI", true), [ClockStyle.Neon] = ("DengXian", true)
    };
    private Typeface? ChineseFace() => ChineseFonts.TryGetValue(_style, out var font)
        ? new Typeface(new FontFamily(font.Family + ", Microsoft YaHei UI"), FontStyles.Normal, font.Bold ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal)
        : null;
    private (Typeface Face, double Spacing) DateFace() => _style switch
    {
        ClockStyle.Neon => (Face(Orbitron, FontWeights.SemiBold), .04),
        ClockStyle.Serif => (Face(InstrumentSerif, italic: true), .01),
        ClockStyle.Wide => (Face(Unbounded, FontWeights.SemiBold), .01),
        ClockStyle.Condensed => (Face(BebasNeue), .04),
        ClockStyle.Rounded => (Face(Fredoka, FontWeights.SemiBold), .02),
        _ => (Plain, 0)
    };

    // Letter spacing is in ems and falls between characters. Digits in a cell run take the widest digit's advance.
    private readonly record struct Run(string Text, Typeface Face, double Size, double Spacing = 0, double Opacity = 1, bool Cells = true);
    private double RunWidth(Run run) => Draw(null, 0, 0, Brushes.White, run);
    // Returns where the run ends.
    private double Draw(DrawingContext? dc, double x, double baseline, Brush paint, Run run)
    {
        KeepClockCachesFresh();
        double spacing = run.Spacing * run.Size, cell = run.Cells ? DigitCell(run) : 0;
        bool dim = dc is not null && run.Opacity < 1 && !_plain;
        if (dim) dc!.PushOpacity(run.Opacity);
        if (!run.Cells && run.Spacing == 0)
        {
            var glyph = GlyphOf(run.Text, run);
            PaintGlyph(dc, glyph.Text, new Point(x, baseline - glyph.Baseline), paint);
            x += glyph.Advance;
        }
        else for (int i = 0; i < run.Text.Length; i++)
        {
            string ch = run.Text[i] is >= '0' and <= '9' ? DigitStrings[run.Text[i] - '0'] : run.Text[i] == ':' ? ":" : run.Text[i].ToString();
            var glyph = GlyphOf(ch, run);
            double advance = glyph.Advance, box = run.Cells && char.IsAsciiDigit(run.Text[i]) ? cell : advance;
            PaintGlyph(dc, glyph.Text, new Point(x + (box - advance) / 2, baseline - glyph.Baseline), paint);
            x += box + (i < run.Text.Length - 1 ? spacing : 0);
        }
        if (dim) dc!.Pop();
        return x;
    }
    private static readonly string[] DigitStrings = ["0", "1", "2", "3", "4", "5", "6", "7", "8", "9"];
    private static readonly Dictionary<(string, Typeface, double, double), (double Advance, double Baseline, FormattedText Text)> GlyphCache = [];
    private static int s_cacheFontVersion = -1;
    private static void KeepClockCachesFresh()
    {
        if (s_cacheFontVersion == Fonts.Version) return;
        s_cacheFontVersion = Fonts.Version;
        GlyphCache.Clear(); DigitCells.Clear(); Inks.Clear(); DigitsInks.Clear(); DigitHeights.Clear(); SampleHeights.Clear();
    }
    private (double Advance, double Baseline, FormattedText Text) GlyphOf(string text, Run run)
    {
        var key = (text, run.Face, run.Size, PixelsPerDip);
        if (GlyphCache.TryGetValue(key, out var cached)) return cached;
        var formatted = Text(text, run, Brushes.White);
        if (GlyphCache.Count >= 512) GlyphCache.Clear();
        return GlyphCache[key] = (formatted.WidthIncludingTrailingWhitespace, formatted.Baseline, formatted);
    }
    // Keep the clock's existing cells and letter spacing, including its embedded clock faces.
    private void PaintGlyph(DrawingContext? dc, FormattedText text, Point origin, Brush paint)
    {
        if (dc == null) return;
        var grid = CompactRaster.Grid(this, PixelsPerDip);
        grid = grid with { X = grid.X * _scale, Y = grid.Y * _scale };
        GlyphPaint.Draw(dc, text, origin, grid, paint is SolidColorBrush ? TextSurface.Behind(this) : null, paint);
    }
    private static readonly Dictionary<(Typeface, double, double), double> DigitCells = [];
    private double DigitCell(Run run)
    {
        KeepClockCachesFresh();
        var key = (run.Face, run.Size, PixelsPerDip);
        if (!DigitCells.TryGetValue(key, out var cell))
        {
            if (DigitCells.Count >= 256) DigitCells.Clear();
            DigitCells[key] = cell = DigitStrings.Max(digit => GlyphOf(digit, run).Advance);
        }
        return cell;
    }
    // In the language of the panel, as the row's other text (CompactText): it picks the face a Chinese character falls back to.
    private FormattedText Text(string text, Run run, Brush paint)
        => new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, run.Face, run.Size, paint, PixelsPerDip);
    // The ink of the run's digit 0, measured from its baseline; once for each face, size and scale, as every line is placed by it.
    private static readonly Dictionary<(Typeface, double, double), Rect> Inks = [];
    private Rect Ink(Run run)
    {
        KeepClockCachesFresh();
        var key = (run.Face, run.Size, PixelsPerDip);
        if (Inks.TryGetValue(key, out var ink)) return ink;
        var zero = Text("0", run, Brushes.White);
        ink = zero.BuildGeometry(new Point()).Bounds;
        ink.Offset(0, -zero.Baseline);
        if (Inks.Count > 512) Inks.Clear();
        return Inks[key] = ink;
    }
    // The baseline that centres the ink of the run's digits on the given height: of all ten of them, as the row's figures are
    // centred (CompactText), so the time does not move up or down as its digits change.
    private double Baseline(Run run, double middle)
    {
        return ClockBaseline(run, InkKind.Digits, middle);
    }
    private double ClockBaseline(Run run, InkKind kind, double middle) =>
        CompactText.PlaceClockText(run.Face, run.Size * _scale, kind, middle * _scale, PixelsPerDip) / _scale;
    private Rect DigitsInk(Run run)
    {
        KeepClockCachesFresh();
        var key = (run.Face, run.Size, PixelsPerDip);
        if (!DigitsInks.TryGetValue(key, out var ink))
        {
            var digits = Text("0123456789", run, Brushes.White);
            ink = digits.BuildGeometry(new Point()).Bounds;
            ink.Offset(0, -digits.Baseline);
            if (ink.IsEmpty) ink = Ink(run);
            if (DigitsInks.Count > 512) DigitsInks.Clear();
            DigitsInks[key] = ink;
        }
        return ink;
    }
    private static readonly Dictionary<(Typeface, double, double), Rect> DigitsInks = [];
    // How tall a face's digits are per DIP of its size.
    private static readonly Dictionary<Typeface, double> DigitHeights = [];
    private double InkPerEm(Typeface face)
    {
        KeepClockCachesFresh();
        if (!DigitHeights.TryGetValue(face, out var height))
        {
            if (DigitHeights.Count >= 256) DigitHeights.Clear();
            DigitHeights[face] = height = Ink(new Run("0", face, 100)).Height / 100;
        }
        return height;
    }
    // How tall a sample character of a face is per DIP of its size.
    private static readonly Dictionary<(Typeface, string), double> SampleHeights = [];
    private double InkPerEm(Typeface face, string sample)
    {
        KeepClockCachesFresh();
        if (!SampleHeights.TryGetValue((face, sample), out var height))
        {
            if (SampleHeights.Count >= 256) SampleHeights.Clear();
            SampleHeights[(face, sample)] = height = Text(sample, new Run(sample, face, 100), Brushes.White).BuildGeometry(new Point()).Bounds.Height / 100;
        }
        return height;
    }

    // Dot matrix: 5 × 7 digits drawn as dots, 0.85 of the pitch across, on the given pitch (2 DIP for the time); only the lit
    // dots are drawn.
    private static readonly Dictionary<char, string[]> DotFont = new()
    {
        ['0'] = ["01110", "10001", "10011", "10101", "11001", "10001", "01110"], ['1'] = ["00100", "01100", "00100", "00100", "00100", "00100", "01110"],
        ['2'] = ["01110", "10001", "00001", "00010", "00100", "01000", "11111"], ['3'] = ["11111", "00010", "00100", "00010", "00001", "10001", "01110"],
        ['4'] = ["00010", "00110", "01010", "10010", "11111", "00010", "00010"], ['5'] = ["11111", "10000", "11110", "00001", "00001", "10001", "01110"],
        ['6'] = ["00110", "01000", "10000", "11110", "10001", "10001", "01110"], ['7'] = ["11111", "00001", "00010", "00100", "01000", "01000", "01000"],
        ['8'] = ["01110", "10001", "10001", "01110", "10001", "10001", "01110"], ['9'] = ["01110", "10001", "10001", "01111", "00001", "00010", "01100"],
        [':'] = ["0", "0", "1", "0", "1", "0", "0"], ['/'] = ["001", "001", "010", "010", "010", "100", "100"], ['-'] = ["000", "000", "000", "111", "000", "000", "000"]
    };
    private double Dots(DrawingContext? dc, string text, double x, double pitch, double middle)
    {
        double dot = .85 * pitch, gap = .9 * pitch;
        double top = middle - (6 * pitch + dot) / 2, start = x;
        for (int i = 0; i < text.Length; i++)
        {
            var rows = DotFont[text[i]];
            double width = (rows[0].Length - 1) * pitch + dot;
            if (dc is not null)
            {
                var brush = GlyphBrush(x + width / 2);
                for (int row = 0; row < rows.Length; row++)
                    for (int column = 0; column < rows[row].Length; column++)
                        if (rows[row][column] == '1') dc.DrawEllipse(brush, null, new Point(x + column * pitch + dot / 2, top + row * pitch + dot / 2), dot / 2, dot / 2);
            }
            x += width + (i < text.Length - 1 ? gap : 0);
        }
        return x - start;
    }

    // Pixel: the dot matrix's digits as solid square blocks with no gap, so each lit block meets its neighbors and the strokes read
    // as one pixel-art glyph. A block is a whole number of device pixels (PixelStairs.Step), 2 DIP for the time. Blocks lie on
    // whole device pixels at every scale: the face starts on a whole device pixel (OnRender), and a block is the device pixels its
    // square covers.
    private double Blocks(DrawingContext? dc, string text, double x, double block, double middle)
    {
        double device = Device;
        double Snap(double value) => Math.Round(value * device, MidpointRounding.AwayFromZero) / device;
        // Seven rows of an odd number of device pixels lie half a pixel off the line either way; they take the upper, as the text does
        // (CompactRaster.Higher).
        double gap = block, top = CompactRaster.Higher((middle - 7 * block / 2) * device) / device, start = x;
        for (int i = 0; i < text.Length; i++)
        {
            var rows = DotFont[text[i]];
            if (dc is not null)
            {
                var brush = GlyphBrush(x + rows[0].Length * block / 2);
                for (int row = 0; row < rows.Length; row++)
                    for (int column = 0; column < rows[row].Length; column++)
                        if (rows[row][column] == '1')
                        {
                            double left = Snap(x + column * block), right = Snap(x + (column + 1) * block);
                            double y = Snap(top + row * block), bottom = Snap(top + (row + 1) * block);
                            dc.DrawRectangle(brush, null, new Rect(left, y, right - left, bottom - y));
                        }
            }
            x += rows[0].Length * block + (i < text.Length - 1 ? gap : 0);
        }
        return x - start;
    }

    // Seven segments with 1.5 DIP strokes, 12 DIP tall at k = 1, leaning 7 degrees; only the lit segments are drawn.
    private const double Stroke = 1.5, Segment = 4.6, SegmentGlyph = Segment + 2 * Stroke - .1, SegmentHeight = 12, Slash = 4;
    private static readonly Dictionary<char, Rect> Segments7 = new()
    {
        ['a'] = new(Stroke - .05, 0, Segment, Stroke), ['b'] = new(Segment + Stroke - .1, Stroke - .25, Stroke, Segment),
        ['c'] = new(Segment + Stroke - .1, Segment + Stroke + .05, Stroke, Segment), ['d'] = new(Stroke - .05, 2 * Segment + Stroke - .2, Segment, Stroke),
        ['e'] = new(0, Segment + Stroke + .05, Stroke, Segment), ['f'] = new(0, Stroke - .25, Stroke, Segment),
        ['g'] = new(Stroke - .05, (2 * Segment + Stroke - .2) / 2, Segment, Stroke)
    };
    private static readonly string[] SegmentMap = ["abcdef", "bc", "abged", "abgcd", "fgbc", "afgcd", "afgedc", "abc", "abcdefg", "abcdfg"];
    private double Segments(DrawingContext? dc, string text, double x, double k, double middle)
    {
        const double gap = 1.4;
        static double Advance(char ch) => ch switch { ':' => Stroke, '/' => Slash, _ => SegmentGlyph };
        double width = text.Sum(Advance) + gap * (text.Length - 1);
        if (dc is null) return width * k;
        dc.PushTransform(new TranslateTransform(x, middle - SegmentHeight / 2 * k));
        dc.PushTransform(new ScaleTransform(k, k));
        dc.PushTransform(new SkewTransform(-7, 0, width / 2, SegmentHeight / 2));
        double left = 0;
        foreach (var ch in text)
        {
            var brush = GlyphBrush(x + (left + Advance(ch) / 2) * k);
            if (ch == ':')
            {
                dc.DrawRoundedRectangle(brush, null, new Rect(left, 3.3, Stroke, Stroke), .6, .6);
                dc.DrawRoundedRectangle(brush, null, new Rect(left, 7.6, Stroke, Stroke), .6, .6);
            }
            else if (ch == '/')
            {
                var slash = new StreamGeometry();
                using (var line = slash.Open())
                {
                    line.BeginFigure(new Point(left, SegmentHeight - .2), true, true);
                    line.LineTo(new Point(left + Stroke, SegmentHeight - .2), false, false);
                    line.LineTo(new Point(left + Slash, 0), false, false);
                    line.LineTo(new Point(left + Slash - Stroke, 0), false, false);
                }
                slash.Freeze();
                dc.DrawGeometry(brush, null, slash);
            }
            else foreach (var key in ch == '-' ? "g" : SegmentMap[ch - '0'])
            {
                var rect = Segments7[key]; rect.Offset(left, 0);
                dc.DrawRoundedRectangle(brush, null, rect, .6, .6);
            }
            left += Advance(ch) + gap;
        }
        dc.Pop(); dc.Pop(); dc.Pop();
        return width * k;
    }

    // Drawn glyphs take whole colors: the gradient's color where the glyph's middle stands, left to right across the face.
    private Brush GlyphBrush(double center)
    {
        if (_colors.Length == 1) return UI.Brush(_colors[0].ToString());
        double t = Math.Clamp((center - _paintStart) / _paintWidth, 0, 1) * (_colors.Length - 1);
        int segment = Math.Min((int)t, _colors.Length - 2);
        var (from, to, f) = (_colors[segment], _colors[segment + 1], t - segment);
        byte Mix(byte a, byte b) => (byte)Math.Round(a * (1 - f) + b * f);
        return UI.Brush(Color.FromRgb(Mix(from.R, to.R), Mix(from.G, to.G), Mix(from.B, to.B)).ToString());
    }
}
