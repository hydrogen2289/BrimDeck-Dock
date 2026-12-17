using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace BrimDeck.TextCompare;

// The collapsed row's text as drawn by mofeng c989184e (before the DirectWrite prototype), copied for comparison.
internal static class OriginalCompactText
{
    // How far the middle of a piece's ink may lie from its line, in device pixels.
    public const double Tolerance = .1;

    // What was drawn, for the check of the row's line (tests/BrimDeck.IslandChecks, "line"): the visual that drew it, the piece,
    // the line it was centred on and its ink's height (of its kind's sample), in the visual's own coordinates. Face is null for
    // glyphs a part draws itself (the clock's dot, pixel and segment digits). Set only while the check runs.
    internal readonly record struct Piece(Visual Owner, string Text, Typeface? Face, double Size, InkKind Kind, double Middle, double Left, double Width, bool Outline, double Ink);
    internal static Action<Piece>? Drawn { get; set; }
    // A part that draws its text itself (the clock) says what it drew, as Draw does.
    internal static void Record(Piece piece) => Drawn?.Invoke(piece);

    // The baseline that puts a piece's ink's middle on middle when it is filled as its outline at the exact place, for a part that
    // fills its glyphs itself (the clock).
    public static double Exact(Typeface face, double size, InkKind kind, double middle, string text)
    {
        KeepFresh();
        return middle + Rise(face, size, kind, 1, kind == InkKind.Wide ? text.Trim() : "").Outline;
    }

    // How tall the ink of a piece of this kind is, by its sample's outline (its own for wide characters), in DIPs.
    public static double InkHeight(Typeface face, double size, InkKind kind, string text)
    {
        KeepFresh();
        return Rise(face, size, kind, 1, kind == InkKind.Wide ? text.Trim() : "").Height;
    }

    // The words cut where the script changes: a run of wide characters, then a run of the others. A space belongs to the run before
    // it (to the run after it at the start).
    public static List<(string Text, InkKind Kind)> Split(string text)
    {
        var pieces = new List<(string, InkKind)>();
        if (string.IsNullOrEmpty(text)) return pieces;
        int start = 0;
        bool? wide = null;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (char.IsWhiteSpace(c)) continue;
            bool w = Wide(c);
            if (wide is { } current && current != w)
            {
                // The spaces before this character stay with the run before.
                int end = i;
                pieces.Add(Piece(text[start..end], current));
                start = end;
            }
            wide = w;
        }
        pieces.Add(Piece(text[start..], wide ?? false));
        return pieces;

        static (string, InkKind) Piece(string part, bool wide) => (part, wide ? InkKind.Wide : Kind(part));
    }

    // Whether a character is Chinese, Japanese or Korean, which stand taller than digits and are fitted apart.
    public static bool Wide(char c) => c is >= '⺀' and <= '鿿' or >= '가' and <= '힯' or >= '豈' and <= '﫿' or >= '＀' and <= '￯';
    public static bool Wide(string text) => text.Any(Wide);

    // The width the words take, in DIPs.
    public static double Width(string text, Typeface face, double size, double dpi)
    {
        KeepFresh();
        double width = 0;
        foreach (var (piece, _) in Split(text)) width += Format(piece, face, size, Brushes.Black, dpi).WidthIncludingTrailingWhitespace;
        return width;
    }

    // Draws the words from x, each piece's middle on the line at middle (both in the coordinates of the visual drawn into, whose
    // top left corner lies on a whole device pixel), and returns their width. runs: brushes of their own for ranges of the words
    // (by index in text; the rest takes brush), as a lyric's sweep colors the characters sung and still to come (MusicMarquee).
    public static double Draw(DrawingContext drawing, Visual owner, string text, Typeface face, double size, Brush brush, double x, double middle, double dpi,
        IReadOnlyList<(int Start, int Length, Brush Brush)>? runs = null)
    {
        KeepFresh();
        dpi = Scale(dpi);
        double start = x;
        int offset = 0;
        foreach (var (piece, kind) in Split(text))
        {
            // A gradient must stay in the visual's coordinates when the text is split into pieces.
            bool cacheDrawing = runs is null && brush is SolidColorBrush { IsFrozen: true };
            var formatted = cacheDrawing ? Format(piece, face, size, brush, dpi) : FormatPainted(piece, face, size, dpi);
            var (baseline, outline) = Place(face, size, kind, middle, dpi, piece);
            double top = baseline - formatted.Baseline;
            if (piece.Trim().Length > 0)
            {
                if (!cacheDrawing) Painted(drawing, piece, face, size, dpi, runs is null ? [(0, piece.Length, brush)] : Ranges(piece.Length, offset, brush, runs), new Point(x, top), outline);
                else
                {
                    var made = Made(formatted, size, brush, dpi, top, outline);
                    drawing.PushTransform(new TranslateTransform(x, 0));
                    drawing.DrawDrawing(made);
                    drawing.Pop();
                }
                if (Drawn is { } record) record(new Piece(owner, piece, face, size, kind, middle, x, formatted.WidthIncludingTrailingWhitespace, outline, InkHeight(face, size, kind, piece)));
            }
            x += formatted.WidthIncludingTrailingWhitespace;
            offset += piece.Length;
        }
        return x - start;
    }

    // The brushes of a piece's characters, from offset in the words, as ranges of one brush each.
    private static List<(int Start, int Length, Brush Brush)> Ranges(int length, int offset, Brush brush, IReadOnlyList<(int Start, int Length, Brush Brush)> runs)
    {
        var each = new Brush[length];
        Array.Fill(each, brush);
        foreach (var (start, count, own) in runs)
            for (int i = Math.Max(start - offset, 0); i < Math.Min(start + count - offset, length); i++) each[i] = own;
        var ranges = new List<(int, int, Brush)>();
        for (int i = 0; i < length;)
        {
            int end = i + 1;
            while (end < length && ReferenceEquals(each[end], each[i])) end++;
            ranges.Add((i, end - i, each[i]));
            i = end;
        }
        return ranges;
    }

    // A piece with brushes of its own, drawn where it stands in the visual drawn into, not moved there by a transform: a brush
    // placed by absolute position (the lyric's sweep) is then where its owner put it. FormattedText and built outline geometry are
    // reused across frames at the same position so moving sweep brushes do not reshape DirectWrite text every frame.
    private static void Painted(DrawingContext drawing, string piece, Typeface face, double size, double dpi, List<(int Start, int Length, Brush Brush)> ranges, Point at, bool outline)
    {
        var text = FormatPainted(piece, face, size, dpi);
        if (!outline)
        {
            foreach (var (start, length, brush) in ranges) text.SetForegroundBrush(brush, start, length);
            drawing.DrawText(text, at);
            return;
        }
        var geomKey = (piece, face, size, dpi, at.X, at.Y);
        if (!PaintedGeometries.TryGetValue(geomKey, out var glyphs))
        {
            glyphs = text.BuildGeometry(at);
            if (glyphs.CanFreeze) glyphs.Freeze();
            if (PaintedGeometries.Count >= 128) PaintedGeometries.Clear();
            PaintedGeometries[geomKey] = glyphs;
        }
        if (ranges.Count == 1) { drawing.DrawGeometry(ranges[0].Brush, Weight(ranges[0].Brush, size, dpi), glyphs); return; }
        foreach (var (start, length, brush) in ranges)
        {
            if (text.BuildHighlightGeometry(at, start, length)?.Bounds is not { IsEmpty: false } box) continue;
            // As high as anything the glyphs or their stroke may reach: only the sides cut the range.
            drawing.PushClip(new RectangleGeometry(new Rect(box.Left, at.Y - size, box.Width, text.Height + 2 * size)));
            drawing.DrawGeometry(brush, Weight(brush, size, dpi), glyphs);
            drawing.Pop();
        }
    }

    // Where a piece of this kind, font and size stands for its ink's middle to lie on middle: its baseline, and whether it is drawn
    // as its outline, as it cannot stand on a whole pixel close enough. For a part that sets its own text (the clock's date). text:
    // the piece, whose own ink places it when it is wide.
    public static (double Baseline, bool Outline) Place(Typeface face, double size, InkKind kind, double middle, double dpi, string text)
    {
        KeepFresh();
        dpi = Scale(dpi);
        var (outlineRise, drawnRise, _) = Rise(face, size, kind, dpi, kind == InkKind.Wide ? text.Trim() : "");
        double baseline = Snap(middle + drawnRise, dpi);
        // Text where it comes within the tolerance with a hundredth of a pixel to spare, so that measured again it is within it.
        return Math.Abs(baseline - drawnRise - middle) * dpi > Tolerance - .01 ? (middle + outlineRise, true) : (baseline, false);
    }

    // The kind a piece of text is centred by (Split cuts mixed text into pieces of one kind).
    public static InkKind Kind(string piece) => piece.Any(Wide) ? InkKind.Wide : piece.Any(char.IsAsciiDigit) ? InkKind.Digits : InkKind.Letters;

    private static double Scale(double dpi) => double.IsFinite(dpi) && dpi > 0 ? dpi : 1;
    private static double Snap(double value, double dpi) => Math.Round(value * dpi, MidpointRounding.AwayFromZero) / dpi;

    // Texts, drawings and measures kept across redraws: the row draws the same figures every second.
    private static readonly Dictionary<(string, Typeface, double, Brush, double), FormattedText> Texts = [];
    private static readonly Dictionary<(FormattedText, double, bool), Drawing> Drawings = [];
    private static readonly Dictionary<(string, Typeface, double, double), FormattedText> PaintedTexts = [];
    private static readonly Dictionary<(string, Typeface, double, double, double, double), Geometry> PaintedGeometries = [];
    private static readonly Dictionary<(Typeface, double, InkKind, double, string), ((double Outline, double Drawn, double Height) Value, LinkedListNode<(Typeface, double, InkKind, double, string)> Node)> Rises = [];
    private static readonly LinkedList<(Typeface, double, InkKind, double, string)> RiseOrder = [];
    private static int _fontSeen = -1;
    private static void KeepFresh()
    {
        if (_fontSeen == Fonts.Version) return;
        _fontSeen = Fonts.Version; ClearCaches(); Rises.Clear(); RiseOrder.Clear();
    }

    // Releases cached FormattedText and DrawingGroup objects on idle trim when the memory mode does not retain caches.
    // Keeps Rises (small numeric metrics) so CJK vertical centering measurements do not re-render RenderTargetBitmaps.
    internal static void ClearCaches()
    {
        Texts.Clear(); Drawings.Clear(); PaintedTexts.Clear(); PaintedGeometries.Clear();
    }

    private static FormattedText Format(string text, Typeface face, double size, Brush brush, double dpi)
    {
        var key = (text, face, size, brush, dpi);
        if (Texts.TryGetValue(key, out var known)) return known;
        if (Texts.Count >= 512) { Texts.Clear(); Drawings.Clear(); }
        return Texts[key] = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, face, size, brush, dpi);
    }

    private static FormattedText FormatPainted(string text, Typeface face, double size, double dpi)
    {
        var key = (text, face, size, dpi);
        if (PaintedTexts.TryGetValue(key, out var known)) return known;
        if (PaintedTexts.Count >= 128) { PaintedTexts.Clear(); PaintedGeometries.Clear(); }
        return PaintedTexts[key] = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, face, size, Brushes.White, dpi);
    }

    // The piece drawn with its top at top, at x 0: as text, or filled as its outline with the stroke that gives its weight back.
    // The height is drawn in, not placed by a transform, which would move a text's baseline to the other pixel (MonitorDraw.BaselineKept).
    private static Drawing Made(FormattedText text, double size, Brush brush, double dpi, double top, bool outline)
    {
        var key = (text, top, outline);
        if (Drawings.TryGetValue(key, out var made)) return made;
        var group = new DrawingGroup();
        using (var context = group.Open())
        {
            if (!outline) context.DrawText(text, new Point(0, top));
            else
            {
                var glyphs = text.BuildGeometry(new Point(0, top));
                if (glyphs.CanFreeze) glyphs.Freeze();
                context.DrawGeometry(brush, Weight(brush, size, dpi), glyphs);
            }
        }
        if (!group.CanFreeze) return group;
        group.Freeze();
        if (Drawings.Count >= 512) Drawings.Clear();
        return Drawings[key] = group;
    }

    // The stroke around an outline that gives it the weight of the text: as the dials' letters (MonitorDraw.Dial), the square root of
    // its size in device pixels, and less below 8 px, where it would close the counters.
    public static Pen Weight(Brush brush, double size, double dpi)
    {
        double pixels = size * dpi;
        var pen = new Pen(brush, Math.Min(.06 * pixels, .17 * Math.Sqrt(pixels)) / dpi) { LineJoin = PenLineJoin.Round };
        // Freezing the pen also freezes its brush.
        if (brush.IsFrozen && pen.CanFreeze) pen.Freeze();
        return pen;
    }

    // How far the middle of the ink of a piece of this kind lies above its baseline, in DIPs: by its outline, and as the screen
    // draws it on a whole-pixel baseline at this scale. Figures and words are measured on a sample of their kind (all ten digits, or
    // capitals), so that a figure keeps its place as its digits change and a word with a descender stands as the others do; wide
    // characters on themselves (own), as their ink differs from one to the next.
    private static (double Outline, double Drawn, double Height) Rise(Typeface face, double size, InkKind kind, double dpi, string own)
    {
        var key = (face, size, kind, dpi, own);
        if (Rises.TryGetValue(key, out var known))
        {
            RiseOrder.Remove(known.Node);
            RiseOrder.AddFirst(known.Node);
            return known.Value;
        }
        string sample = kind switch { InkKind.Wide => own.Length > 0 ? own : "国中永", InkKind.Digits => "0123456789", _ => "HEXZ" };
        // White, as the island's text mostly is: the screen weighs a text's edges by its brightness.
        var text = new FormattedText(sample, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, face, size, Brushes.White, dpi);
        var bounds = text.BuildGeometry(new Point()).Bounds;
        double outline = bounds.IsEmpty ? .35 * size : text.Baseline - (bounds.Top + bounds.Bottom) / 2;
        double drawn = DrawnRise(text, dpi) ?? outline;
        var value = (outline, drawn, bounds.IsEmpty ? .7 * size : bounds.Height);
        var node = RiseOrder.AddFirst(key);
        Rises[key] = (value, node);
        while (RiseOrder.Count > 256)
        {
            var oldest = RiseOrder.Last!.Value;
            RiseOrder.RemoveLast();
            Rises.Remove(oldest);
        }
        return value;
    }

    // The ink's middle above the baseline as drawn on a whole-pixel baseline: each row's most opaque pixel says how much of the row
    // the ink covers, so the edges come to a fraction.
    private static double? DrawnRise(FormattedText text, double dpi)
    {
        double baseline = Math.Ceiling(text.Baseline * dpi + 4) / dpi;
        int width = (int)Math.Ceiling((text.WidthIncludingTrailingWhitespace + 8) * dpi), height = (int)Math.Ceiling((text.Height + 8) * dpi);
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen()) context.DrawText(text, new Point(4, baseline - text.Baseline));
        var picture = new RenderTargetBitmap(width, height, 96 * dpi, 96 * dpi, PixelFormats.Pbgra32);
        picture.Render(visual);
        var pixels = new byte[width * height * 4];
        picture.CopyPixels(pixels, width * 4, 0);
        var (first, last, firstAlpha, lastAlpha) = AlphaSpan(pixels, width, height, .02);
        if (first < 0) return null;
        return baseline - (first + 1 - firstAlpha + last + lastAlpha) / 2 / dpi;
    }

    // Finds the topmost and bottommost rows whose maximum alpha exceeds threshold, along with those edge row alphas.
    internal static (int First, int Last, double FirstAlpha, double LastAlpha) AlphaSpan(byte[] pixels, int width, int height, double threshold)
    {
        int first = -1, last = -1;
        double firstAlpha = 0, lastAlpha = 0;
        for (int y = 0; y < height; y++)
        {
            byte max = 0;
            int row = y * width * 4 + 3;
            for (int x = 0; x < width; x++, row += 4)
                if (pixels[row] > max) max = pixels[row];
            double alpha = max / 255.0;
            if (alpha > threshold)
            {
                if (first < 0) { first = y; firstAlpha = alpha; }
                last = y; lastAlpha = alpha;
            }
        }
        return (first, last, firstAlpha, lastAlpha);
    }
}
