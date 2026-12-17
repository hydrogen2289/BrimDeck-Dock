using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Media;
using BrimDeck.Core.Notices;

namespace BrimDeck;

// The marks of BrimDeck's own notices: a ring in the notice's color, as the collapsed row draws a quota or a device, with a solid
// glyph in the text color inside. A call (green while it rings, the danger color once it has stopped), the bell of a summary, and
// the notices BrimDeck sends itself that name a glyph ("glyph:<kind>", optionally ":<tone>"): mail, an event, a weather warning in
// its level's color, rain. The inside is left clear, so the mark reads on any theme and on a see-through surface.
internal enum NoticeMarkKind { Phone, Bell, Mail, Calendar, Warning, Rain }

internal static class NoticeMarks
{
    // The glyph's largest side as a share of the ring's outer diameter, and the ring's stroke: 7.5 % of the diameter, never thinner
    // than the collapsed row's rings (1.5 at 16).
    public const double GlyphShare = 10.0 / 24;
    public static double Stroke(double diameter) => Math.Max(diameter * .075, Math.Min(1.5, diameter * .094));

    // The ring colors of the kinds without a theme color of their own, made readable on the theme where they are drawn.
    private static readonly Color Coral = Hex("#E5A385"), Blue = Hex("#6FA0F2"), Violet = Hex("#B9A8FF"), Teal = Hex("#7FD1C4"), Orange = Hex("#EDA067");
    private static Color Hex(string hex) => (Color)ColorConverter.ConvertFromString(hex);

    // The mark a glyph reference names, with its ring color in a look; null for a glyph without a mark (it is drawn as a line glyph
    // on a plate, NoticeLetter.Plate).
    public static (NoticeMarkKind Kind, Color Ring)? Of(string? iconRef, PanelLook look)
    {
        if (iconRef is not { Length: > 6 } || !iconRef.StartsWith("glyph:", StringComparison.Ordinal)) return null;
        var name = iconRef[6..];
        int colon = name.IndexOf(':');
        string tone = colon > 0 ? name[(colon + 1)..] : "";
        if (colon > 0) name = name[..colon];
        return name switch
        {
            "mail" or "email" => (NoticeMarkKind.Mail, look.Readable(Blue)),
            "calendar" or "event" => (NoticeMarkKind.Calendar, look.Readable(Violet)),
            "cloud" => (NoticeMarkKind.Rain, look.Readable(Teal)),
            "warning" => (NoticeMarkKind.Warning, tone switch
            {
                "blue" => look.Readable(Blue), "orange" => look.Readable(Orange), "red" => look.ColorOf("danger"), _ => look.ColorOf("caution")
            }),
            _ => null
        };
    }

    // The glyph reference of a weather warning of a level (WeatherNotices).
    public static string WarningRef(Core.WarningTone tone) => "glyph:warning:" + tone.ToString().ToLowerInvariant();

    public static Color Bell(PanelLook look) => look.Readable(Coral);

    public static NoticeMark Mark(NoticeMarkKind kind, double diameter, Color ring, PanelLook look)
        => new(kind, ring, look.ColorOf("textPrimary")) { Width = diameter, Height = diameter, IsHitTestVisible = false };

    // The glyphs, on a 24 unit grid: solid shapes, with the parts that show the inside (the envelope's flap, the calendar's rule and
    // day, the warning's mark) cut out of them. Each is made once, centred on its own bounds and scaled to a largest side of 1.
    private static readonly Dictionary<NoticeMarkKind, Geometry> Glyphs = [];

    public static Geometry Glyph(NoticeMarkKind kind)
    {
        if (Glyphs.TryGetValue(kind, out var known)) return known;
        var shape = kind switch
        {
            NoticeMarkKind.Phone => Parse("M 7.2 3.2 c 0.6 -0.2 1.3 0 1.6 0.6 l 1.6 3.1 c 0.3 0.6 0.2 1.3 -0.3 1.7 l -1.3 1.1 c -0.3 0.3 -0.4 0.7 -0.2 1.1 1.1 2.1 2.8 3.8 4.9 4.9 0.4 0.2 0.8 0.1 1.1 -0.2 l 1.1 -1.3 c 0.4 -0.5 1.1 -0.6 1.7 -0.3 l 3.1 1.6 c 0.6 0.3 0.8 1 0.6 1.6 l -0.6 1.7 c -0.5 1.4 -1.9 2.3 -3.4 2.1 C 11.1 19.9 4.1 12.9 3.1 6.9 c -0.2 -1.5 0.7 -2.9 2.1 -3.4 z"),
            NoticeMarkKind.Bell => Parse("M 12 3 C 8.9 3 6.6 5.4 6.6 8.5 v 3.6 L 5 14.8 c -0.4 0.7 0.1 1.5 0.9 1.5 h 12.2 c 0.8 0 1.3 -0.8 0.9 -1.5 l -1.6 -2.7 V 8.5 C 17.4 5.4 15.1 3 12 3 z M 9.6 17.6 a 2.5 2.5 0 0 0 4.8 0 z"),
            NoticeMarkKind.Mail => Cut(new RectangleGeometry(new Rect(2, 4.5, 20, 15), 2.6, 2.6), Line("M 3.6 6.4 L 12 12.4 L 20.4 6.4", 2)),
            NoticeMarkKind.Calendar => Calendar(),
            NoticeMarkKind.Warning => Cut(Parse("M 10.3 3.6 c 0.75 -1.3 2.65 -1.3 3.4 0 l 7.9 13.7 c 0.75 1.3 -0.2 2.9 -1.7 2.9 H 4.1 c -1.5 0 -2.45 -1.6 -1.7 -2.9 z"),
                Union(Line("M 12 8.8 L 12 13.2", 2.4), new EllipseGeometry(new Point(12, 16.5), 1.4, 1.4))),
            _ => Union(Parse("M 7.2 14.6 C 4.9 14.6 3 12.9 3 10.7 c 0 -2 1.6 -3.7 3.7 -3.9 C 7.4 4.1 9.7 2.2 12.5 2.2 c 3 0 5.4 2.2 5.8 5 2 0.2 3.5 1.8 3.5 3.8 0 2 -1.7 3.6 -3.8 3.6 z"),
                Union(Line("M 8 17.8 L 7 20.2", 2.2), Union(Line("M 12.2 17.8 L 11.2 20.2", 2.2), Line("M 16.4 17.8 L 15.4 20.2", 2.2))))
        };
        var bounds = shape.Bounds;
        double unit = 1 / Math.Max(bounds.Width, bounds.Height);
        var group = new TransformGroup();
        group.Children.Add(new TranslateTransform(-(bounds.X + bounds.Width / 2), -(bounds.Y + bounds.Height / 2)));
        group.Children.Add(new ScaleTransform(unit, unit));
        var geometry = new PathGeometry();
        geometry.AddGeometry(shape);
        geometry.Transform = group;
        geometry.Freeze();
        return Glyphs[kind] = geometry;
    }

    // The calendar: a page whose header rule, rings' gaps and a day are cut out, with the two rings standing above it.
    private static Geometry Calendar()
    {
        var page = new RectangleGeometry(new Rect(3, 4.5, 18, 16.5), 3, 3);
        Geometry Tab(double x) => new RectangleGeometry(new Rect(x, 2.4, 2.2, 4.6), 1.1, 1.1);
        Geometry Gap(double x) => new RectangleGeometry(new Rect(x, 2.4, 2.2, 4.6), 1.1, 1.1).GetWidenedPathGeometry(new Pen(Brushes.Black, 1.2));
        var cuts = Union(Union(Gap(6.8), Gap(15)), Union(new RectangleGeometry(new Rect(3, 9.2, 18, 1.8)), new RectangleGeometry(new Rect(6.5, 13.2, 3, 3), .8, .8)));
        return Union(Cut(page, cuts), Union(Tab(6.8), Tab(15)));
    }

    private static Geometry Parse(string data) => Geometry.Parse(data);
    private static Geometry Line(string data, double width)
        => Geometry.Parse(data).GetWidenedPathGeometry(new Pen(Brushes.Black, width) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round });
    private static Geometry Union(Geometry a, Geometry b) => new CombinedGeometry(GeometryCombineMode.Union, a, b);
    private static Geometry Cut(Geometry a, Geometry b) => new CombinedGeometry(GeometryCombineMode.Exclude, a, b);
}

// One mark, drawn from its own middle: the ring inside its bounds and the glyph at the share of the diameter, a warning's raised
// slightly so the triangle's weight sits on the middle.
internal sealed class NoticeMark(NoticeMarkKind kind, Color ring, Color ink) : FrameworkElement
{
    public NoticeMarkKind Kind => kind;

    protected override Size MeasureOverride(Size availableSize) => new(double.IsNaN(Width) ? 0 : Width, double.IsNaN(Height) ? 0 : Height);

    protected override void OnRender(DrawingContext drawing)
    {
        double diameter = Math.Min(ActualWidth, ActualHeight);
        if (diameter <= 0) return;
        var middle = new Point(ActualWidth / 2, ActualHeight / 2);
        double stroke = NoticeMarks.Stroke(diameter);
        drawing.DrawEllipse(null, NoticeBadges.Pen(ring, stroke), middle, (diameter - stroke) / 2, (diameter - stroke) / 2);
        double glyph = diameter * NoticeMarks.GlyphShare, lift = kind == NoticeMarkKind.Warning ? diameter * .0116 : 0;
        drawing.PushTransform(new TranslateTransform(middle.X, middle.Y - lift));
        drawing.PushTransform(new ScaleTransform(glyph, glyph));
        drawing.DrawGeometry(NoticeBadges.Brush(ink), null, NoticeMarks.Glyph(kind));
        drawing.Pop(); drawing.Pop();
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new MarkPeer(this);

    private sealed class MarkPeer(NoticeMark owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Image;
        protected override string GetClassNameCore() => nameof(NoticeMark);
        protected override bool IsContentElementCore() => !string.IsNullOrEmpty(AutomationProperties.GetName(Owner));
    }
}
