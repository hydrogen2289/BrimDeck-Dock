using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using BrimDeck.Core;
using BrimDeck.Core.Agents;

namespace BrimDeck;

// The collapsed row's stacks of round icons (the unread notices' applications, the coding agents' sessions): each icon round,
// each next one further right and on top. The one on top stands apart from the one it covers by a gap: what lies under its round
// is cut away (Stack, State's badge) rather than covered by an outline of the surface's color, which showed as a white or black
// ring over anything else behind the row (a see-through surface, the cover's backdrop, a theme's gradient). The front icon of the agents carries the state of its session: a ring around it (turning while it works, slowly
// brightening and dimming while it waits for the user, still once it is done) and a badge at its upper right.
internal static class CompactStacks
{
    private static readonly Geometry s_trayGeometry = FrozenGeometry("M 1.5,8.5 L 3.5,3 H 12.5 L 14.5,8.5 V 12 A 1,1 0 0 1 13.5,13 H 2.5 A 1,1 0 0 1 1.5,12 Z M 1.5,8.5 H 5.5 L 6.5,10 H 9.5 L 10.5,8.5 H 14.5");
    private static readonly Geometry s_badgeApproval = FrozenGeometry("M 5,2.2 V 5.6 M 5,7.6 V 7.65");
    private static readonly Geometry s_badgeQuestion = FrozenGeometry("M 3.4,3.6 Q 3.5,2 5,2 Q 6.6,2 6.6,3.5 Q 6.6,4.5 5.6,5 Q 5,5.3 5,6 M 5,7.7 V 7.75");
    private static readonly Geometry s_badgeDone = FrozenGeometry("M 3,5.2 L 4.4,6.6 L 7.1,3.7");
    private static Geometry FrozenGeometry(string data) { var g = Geometry.Parse(data); g.Freeze(); return g; }

    // An icon's diameter with the gap around it, at the row's scale.
    public static double Diameter(double s) => CompactMusicLayout.Whole(19 * s);
    private static double Outline(double s) => Math.Max(1, Math.Round(1.5 * s * 2) / 2);
    // How far each next icon stands from the one before it: they overlap by about 40%.
    private static double Step(double s) => Diameter(s) - CompactMusicLayout.Whole(7.5 * s);
    // The room the state's ring takes around the front icon.
    public static double RingPad(double s) => Math.Max(1.5, Math.Round(1.5 * s * 2) / 2);

    // The application's icon, inside the gap around it. The picture is cut round: one with a plate of its own (most icons) fills the
    // circle, its transparent margin left out; a mark on a transparent ground (a logo with no plate) sits smaller on a plate of
    // the panel's fill, so that it reads on any theme. Without a picture, the name's first letter in the accent color, or the glyph
    // iconRef names (NoticeLetter.GlyphOf).
    public static FrameworkElement Icon(BitmapSource? image, double size, double s, PanelLook look, string? name, Color accent, string? iconRef = null)
    {
        double edge = Outline(s), inner = size - 2 * edge;
        var grid = Round(size);
        FrameworkElement face;
        if (image is null)
        {
            // BrimDeck's own notices that name a glyph draw their ring (NoticeMarks), which needs no cutting round.
            face = NoticeLetter.Plate(name, inner, accent, iconRef: iconRef, look: look);
            if (face is not NoticeMark) face.Clip = StreamedGeometry.Circle(new Point(inner / 2, inner / 2), inner / 2, filled: true);
        }
        else
        {
            var (box, plated, dark) = Shape(image);
            var brush = new ImageBrush(image) { Stretch = Stretch.UniformToFill, ViewboxUnits = BrushMappingMode.RelativeToBoundingBox };
            RenderOptions.SetBitmapScalingMode(brush, BitmapScalingMode.HighQuality);
            if (plated)
            {
                // A plate's rounded corners fall outside the circle: the middle of the plate shows, a little larger than the box.
                double cut = Math.Min(box.Width, box.Height) * .06;
                brush.Viewbox = new Rect(box.X + cut, box.Y + cut, Math.Max(.01, box.Width - 2 * cut), Math.Max(.01, box.Height - 2 * cut));
                if (brush.CanFreeze) brush.Freeze();
                face = Disc(inner, brush);
            }
            else
            {
                brush.Stretch = Stretch.Uniform; brush.Viewbox = box;
                if (brush.CanFreeze) brush.Freeze();
                // A dark mark (a logo drawn for a light taskbar) on a light plate, a light one on the panel's fill.
                var mark = new Grid { Width = inner, Height = inner, UseLayoutRounding = false };
                mark.Children.Add(Disc(inner, dark ? UI.Brush("#ECECF0") : UI.Brush(look.FillSelected)));
                double side = Math.Round(inner * .64);
                mark.Children.Add(new Rectangle { Width = side, Height = side, Fill = brush, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
                face = mark;
            }
        }
        face.HorizontalAlignment = HorizontalAlignment.Center; face.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(face);
        return grid;
    }

    // A round plate of the panel's fill inside the same gap, holding a glyph (the bell, a phone).
    public static FrameworkElement Plate(double size, double s, PanelLook look, FrameworkElement glyph)
    {
        double inner = size - 2 * Outline(s);
        var grid = Round(size);
        var disc = Disc(inner, UI.Brush(look.FillSelected));
        disc.HorizontalAlignment = HorizontalAlignment.Center; disc.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(disc);
        glyph.HorizontalAlignment = HorizontalAlignment.Center; glyph.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(glyph);
        return grid;
    }

    // BrimDeck's own marks (NoticeMarks) inside the same gap as an icon: a ring in the mark's color with its glyph inside.
    public static FrameworkElement Marked(double size, double s, PanelLook look, NoticeMarkKind kind, Color ring)
    {
        var grid = Round(size);
        var mark = NoticeMarks.Mark(kind, size - 2 * Outline(s), ring, look);
        mark.HorizontalAlignment = HorizontalAlignment.Center; mark.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(mark);
        return grid;
    }

    // The bell of the notices' count when the applications' icons are off.
    public static FrameworkElement Bell(double size, double s, PanelLook look) => Marked(size, s, look, NoticeMarkKind.Bell, NoticeMarks.Bell(look));

    // A call's mark: a phone in a ring, green while it rings, with a ring that keeps spreading out from it (animate false: still);
    // in the danger color once it has stopped.
    public static FrameworkElement Call(double size, double s, PanelLook look, bool ringing, bool animate)
    {
        if (!ringing) return Marked(size, s, look, NoticeMarkKind.Phone, look.ColorOf("danger"));
        var green = look.ColorOf("success");
        var grid = Round(size);
        double inner = size - 2 * Outline(s);
        var wave = RingShape(inner, Math.Max(1, s), UI.Brush(Color.FromArgb(150, green.R, green.G, green.B)));
        wave.HorizontalAlignment = HorizontalAlignment.Center; wave.VerticalAlignment = VerticalAlignment.Center;
        wave.Opacity = 0;
        var spread = new ScaleTransform(1, 1, inner / 2, inner / 2);
        wave.RenderTransform = spread;
        grid.Children.Add(wave);
        var phone = NoticeMarks.Mark(NoticeMarkKind.Phone, inner, green, look);
        phone.HorizontalAlignment = HorizontalAlignment.Center; phone.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(phone);
        if (animate)
            new DrivenMotion(grid, t =>
            {
                double p = (t % 1.6) / 1.6;
                double ease = 1 - (1 - p) * (1 - p);
                spread.ScaleX = spread.ScaleY = .9 + .55 * ease;
                wave.Opacity = 1 - p;
            }, () =>
            {
                spread.ScaleX = spread.ScaleY = 1;
                wave.Opacity = 0;
            }).Attach();
        return grid;
    }

    // The circles inside one another are placed at their exact middles: an outline of 1.5 leaves 1.5 on each side, which layout rounding
    // took as 2 on the left and the top, one rounding per circle, so the icon stood about a DIP right of and below its ring.
    private static Grid Round(double size) => new() { Width = size, Height = size, IsHitTestVisible = false, UseLayoutRounding = false };

    // A filled or stroked circle backed by a cached frozen StreamGeometry so WPF never re-converts EllipseGeometry on bounds passes.
    private static Path Disc(double size, Brush fill) => new()
    {
        Width = size, Height = size, Data = StreamedGeometry.Circle(new Point(size / 2, size / 2), size / 2, filled: true),
        Fill = fill, IsHitTestVisible = false
    };
    private static Path RingShape(double size, double stroke, Brush? brush = null) => new()
    {
        Width = size, Height = size, Data = StreamedGeometry.Circle(new Point(size / 2, size / 2), Math.Max(0, (size - stroke) / 2)),
        Stroke = brush, StrokeThickness = stroke, IsHitTestVisible = false
    };

    // The icons from left to right, each next one on top. An icon may stand in a state's ring (Pad: the ring's room around it),
    // which leaves the icons' spacing as it is: the icons themselves keep one step apart. Each icon is cut away where the round of
    // any icon after it lies, so that whatever is behind the row shows through the gap.
    public static FrameworkElement Stack(IReadOnlyList<(FrameworkElement Icon, double Pad)> icons, double s)
    {
        double size = Diameter(s), step = Step(s);
        double most = icons.Count == 0 ? 0 : icons.Max(item => item.Pad), first = icons.Count == 0 ? 0 : icons[0].Pad, last = icons.Count == 0 ? 0 : icons[^1].Pad;
        double width = first + Math.Max(0, icons.Count - 1) * step + size + last, height = size + 2 * most;
        var canvas = new Canvas { Width = width, Height = height, IsHitTestVisible = false };
        for (int i = 0; i < icons.Count; i++)
        {
            var (icon, pad) = icons[i];
            Canvas.SetLeft(icon, first + i * step - pad); Canvas.SetTop(icon, most - pad);
            canvas.Children.Add(icon);
        }
        for (int i = 0; i < icons.Count - 1; i++)
        {
            var (under, pad) = icons[i];
            double left = first + i * step - pad, top = most - pad;
            var rounds = new GeometryGroup();
            for (int j = i + 1; j < icons.Count; j++)
            {
                var (over, overPad) = icons[j];
                double rx = over.Width / 2, ry = over.Height / 2;
                rounds.Children.Add(new EllipseGeometry(new Point(first + j * step - overPad + rx - left, most - overPad + ry - top), rx, ry));
            }
            under.Clip = Without(under.Width, under.Height, rounds);
        }
        return canvas;
    }

    // The row's words beside a stack, as the other parts' (the file transfer's count): 11.5 at scale 1, semibold.
    public static CompactWords Words(string text, double s, string color) => new(text, CompactMusicLayout.Half(11.5 * s), color, FontWeights.SemiBold);

    // A stack and the words after it, as one fixed part: it starts and ends on whole device pixels (see TransferBadge). reserve:
    // the words' widest form, whose width the part keeps while the words change within it (a running time).
    public static Grid Row(FrameworkElement stack, CompactWords? words, double s, double dpi, string? reserve = null)
    {
        // The icons and the words are centred on the part's midline (CompactLine, CompactText): the words take the part's height.
        double height = Math.Max(stack.Height, CompactMusicLayout.Whole(16 * s)), middle = CompactLine.Middle(height, dpi);
        stack.HorizontalAlignment = HorizontalAlignment.Left; stack.VerticalAlignment = VerticalAlignment.Top;
        stack.UseLayoutRounding = false; stack.Margin = new Thickness(0, middle - stack.Height / 2, 0, 0);
        var row = new Grid { Height = height, Background = Brushes.Transparent };
        row.Children.Add(stack);
        double width = stack.Width;
        if (words is not null)
        {
            double wordsWidth = words.WordsWidth;
            if (reserve is not null) wordsWidth = Math.Max(wordsWidth, Words(reserve, s, "#000000").WordsWidth);
            double start = DevicePixels.Up(stack.Width + CompactMusicLayout.Whole(5 * s), dpi);
            words.HorizontalAlignment = HorizontalAlignment.Left; words.VerticalAlignment = VerticalAlignment.Top;
            words.Margin = new Thickness(start, 0, 0, 0); words.Height = height;
            row.Children.Add(words);
            width = start + wordsWidth;
        }
        row.Width = DevicePixels.Up(width, dpi);
        return row;
    }

    // The file transfer's count (CompactPart.Transfer): a tray and the number of files, as one fixed part.
    public static Grid Tray(int count, double scale, double dpi, PanelLook look)
    {
        double s = CompactMusicLayout.SafeScale(scale), icon = CompactMusicLayout.Whole(14 * s), gap = CompactMusicLayout.Whole(3 * s);
        // The number starts on a whole device pixel and the badge ends on one. Layout rounding moves a margin that lies between two
        // pixels onto the next (17 DIPs are 25.5 pixels at 150% and become 26), which took the room from the number: a count of two
        // digits no longer fit and, wrapping as every TextBlock does by default (App.xaml), stood on two lines cut by the badge.
        double start = DevicePixels.Up(icon + gap, dpi);
        var number = Words(count.ToString(CultureInfo.InvariantCulture), s, look.Primary);
        double digits = number.WordsWidth;
        number.HorizontalAlignment = HorizontalAlignment.Left; number.VerticalAlignment = VerticalAlignment.Top;
        number.Margin = new Thickness(start, 0, 0, 0);
        // The tray and the number are centred on the part's midline (CompactLine, CompactText). The number used to be centred by its
        // line box and the tray by its box, whose drawing lay half a unit low: both stood a device pixel below the figures and the
        // rings beside them (150 %).
        double height = CompactMusicLayout.Whole(16 * s), middle = CompactLine.Middle(height, dpi);
        number.Height = height;
        var badge = new Grid { Width = DevicePixels.Up(start + digits, dpi), Height = height, Background = Brushes.Transparent };
        // The tray on the 16 unit grid of the row's other marks (PowerIcons), scaled to the icon's size with the same 1.35 DIP line,
        // rather than a larger drawing stretched to fit, which thickened and blurred it. It spans 3 to 13, about the grid's centre.
        double grid = icon / 16;
        var trayScale = new ScaleTransform(grid, grid); trayScale.Freeze();
        var tray = new Path
        {
            Data = s_trayGeometry,
            Stroke = UI.Brush(look.Secondary), StrokeThickness = 1.35 / grid, StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
            Width = 16, Height = 16, LayoutTransform = trayScale, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            UseLayoutRounding = false, Margin = new Thickness(0, middle - icon / 2, 0, 0)
        };
        badge.Children.Add(tray); badge.Children.Add(number);
        return badge;
    }

    private static readonly (double At, double Value)[] s_shakeFrames = [(0.0, 0.0), (1.68, 0.0), (1.82, -10.0), (1.97, 9.0), (2.11, -5.0), (2.26, 0.0)];
    private static readonly (double At, double Value)[] s_popFrames = [(0.0, 1.0), (1.68, 1.0), (1.87, 1.25), (2.06, 1.0)];

    // The front icon of the agents in its state's ring, with its badge. animate false leaves everything still.
    public static FrameworkElement State(FrameworkElement icon, AgentState state, double s, PanelLook look, bool animate)
    {
        double size = Diameter(s), pad = RingPad(s), whole = size + 2 * pad, stroke = Math.Max(1, Math.Round(1.25 * s * 2) / 2);
        var grid = new Grid { Width = whole, Height = whole, IsHitTestVisible = false, UseLayoutRounding = false };
        // The ring and the icon, under the badge: they are cut away round the badge, so that it stands apart by a gap.
        var body = new Grid { Width = whole, Height = whole, UseLayoutRounding = false };
        grid.Children.Add(body);
        bool waits = state is AgentState.Approval or AgentState.Question;
        var color = look.ColorOf(waits ? "caution" : state == AgentState.Working ? "working" : "success");
        var brush = UI.Brush(color);
        var ring = RingShape(whole, stroke);
        DrivenMotion? motion = null;
        if (state == AgentState.Working)
        {
            // A quarter and a little more of the ring in the working color, over the whole ring faint, turning once every 1.1 s.
            ring.Stroke = UI.Brush(Color.FromArgb(56, color.R, color.G, color.B));
            body.Children.Add(ring);
            var spinner = new SpinnerSprite(whole, stroke, color);
            body.Children.Add(spinner);
            if (animate) motion = new(spinner, t => spinner.SetPhase((t % 1.1) / 1.1), spinner.Rest);
        }
        else
        {
            ring.Stroke = brush;
            body.Children.Add(ring);
        }
        icon.HorizontalAlignment = HorizontalAlignment.Center; icon.VerticalAlignment = VerticalAlignment.Center;
        body.Children.Add(icon);
        if (state != AgentState.Working)
        {
            var badge = Badge(state, s, color);
            grid.Children.Add(badge);
            // Where the badge lies: at the upper right, standing out by its margin (Badge).
            double r = badge.Width / 2;
            body.Clip = Without(whole, whole, new EllipseGeometry(new Point(whole - badge.Margin.Right - r, badge.Margin.Top + r), r, r));
            if (waits && animate)
            {
                // The ring brightens and dims; every 2.4 s the icon gives a short shake and the badge a small pop.
                var nudge = new RotateTransform(0, size / 2, size / 2);
                icon.RenderTransform = nudge;
                var pop = new ScaleTransform(1, 1, badge.Width / 2, badge.Height / 2);
                badge.RenderTransform = pop;
                motion = new(grid, t =>
                {
                    double pulse = t % 1.6;
                    double u = pulse <= .8 ? pulse / .8 : (1.6 - pulse) / .8;
                    ring.Opacity = 1 - .6 * Math.Sin(Math.PI * .5 * u);
                    double cycle = t % 2.4;
                    nudge.Angle = EvalSineKeyFrames(cycle, s_shakeFrames);
                    double sc = EvalSineKeyFrames(cycle, s_popFrames);
                    pop.ScaleX = pop.ScaleY = sc;
                }, () =>
                {
                    ring.Opacity = 1;
                    nudge.Angle = 0;
                    pop.ScaleX = pop.ScaleY = 1;
                });
            }
        }
        motion?.Attach();
        return grid;
    }

    private static double EvalSineKeyFrames(double t, ReadOnlySpan<(double At, double Value)> frames)
    {
        if (t <= frames[0].At) return frames[0].Value;
        for (int i = 1; i < frames.Length; i++)
        {
            if (t <= frames[i].At)
            {
                double span = frames[i].At - frames[i - 1].At;
                double u = span > 0 ? (t - frames[i - 1].At) / span : 1;
                double ease = Math.Sin(Math.PI * .5 * u);
                return frames[i - 1].Value + (frames[i].Value - frames[i - 1].Value) * ease;
            }
        }
        return frames[^1].Value;
    }

    // The badge at the icon's upper right: "!" for an approval, "?" for a question, a tick once done; dark on the state's color,
    // inside a gap that State cuts out of the icon.
    private static FrameworkElement Badge(AgentState state, double s, Color color)
    {
        double size = CompactMusicLayout.Whole(9.5 * s), edge = Math.Max(1, Math.Round(s * 2) / 2), inner = size - 2 * edge;
        var badge = new Grid { Width = size, Height = size, UseLayoutRounding = false, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, -edge, -edge, 0) };
        var disc = Disc(inner, UI.Brush(color));
        disc.HorizontalAlignment = HorizontalAlignment.Center; disc.VerticalAlignment = VerticalAlignment.Center;
        badge.Children.Add(disc);
        var ink = UI.Brush(Color.FromRgb(0x10, 0x10, 0x12));
        // Drawn on a 10-unit square, so each mark sits in the middle of the badge whatever the font.
        var data = state switch
        {
            AgentState.Approval => s_badgeApproval,
            AgentState.Question => s_badgeQuestion,
            _ => s_badgeDone
        };
        var badgeScale = new ScaleTransform(inner / 10, inner / 10); badgeScale.Freeze();
        badge.Children.Add(new Path
        {
            Data = data, Stroke = ink, StrokeThickness = 1.55, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round,
            Width = 10, Height = 10, Stretch = Stretch.None, LayoutTransform = badgeScale,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        });
        return badge;
    }

    // The element's box (and well beyond it) less the given shape, as a clip; frozen, as it never moves, and combined once
    // (StreamedGeometry): a CombinedGeometry is combined afresh on every render pass that asks for its bounds.
    private static Geometry Without(double width, double height, Geometry hole)
    {
        return StreamedGeometry.From(new CombinedGeometry(GeometryCombineMode.Exclude, new RectangleGeometry(new Rect(-width, -height, 3 * width, 3 * height)), hole));
    }

    // Pre-rendered frozen sprite ring for the working spinner: eliminates per-frame vector arc tessellation and stroke expansion
    // in wpfgfx. A turn takes 1.1 s: 33 pictures (~150 KB shared) give a new one on every frame at 30 frames a second, and every
    // other frame at 15; at 60 (MemoryPlan.AgentFrames) it takes 66, so each frame still turns it. A change of the mode takes the
    // other set at the next frame.
    private sealed class SpinnerSprite : FrameworkElement
    {
        private static int FrameCount => RowFrames.Plan.AgentFrames >= 60 ? 66 : 33;
        private static readonly Dictionary<(int Px, int StrokeQ, uint Argb, int Count), Frames> Cache = [];
        // The pictures of one turn: their pixels (premultiplied BGRA, one after another), which the row's layer copies from, and
        // each as a bitmap for WPF, made when WPF first draws it.
        private sealed class Frames(int px, int count, byte[] pixels, double dpi)
        {
            public readonly int Px = px, Length = count;
            public readonly byte[] Pixels = pixels;
            private readonly BitmapSource?[] _pictures = new BitmapSource?[count];
            public int Bytes => Px * Px * 4;
            public BitmapSource this[int index]
            {
                get
                {
                    if (_pictures[index] is { } made) return made;
                    var bitmap = BitmapSource.Create(Px, Px, 96 * dpi, 96 * dpi, PixelFormats.Pbgra32, null, Pixels.AsSpan(index * Bytes, Bytes).ToArray(), Px * 4);
                    bitmap.Freeze();
                    return _pictures[index] = bitmap;
                }
            }
        }
        private readonly double _size, _stroke;
        private readonly Color _color;
        private readonly ImageDrawing _drawing = new();
        private Frames? _frames;
        private double _dpi;
        private int _index = -1;
        // While the row stands still the turning arc is drawn by the row's layer (RowLayer) and the drawing here holds no
        // picture: _onLayer, and the picture the layer shows (_shown). _pixels is one picture's pixels, as the layer takes them.
        private readonly RowPiece _piece;
        private bool _onLayer;
        private int _shown = -1;

        public SpinnerSprite(double size, double stroke, Color color)
        {
            _size = size; _stroke = stroke; _color = color;
            Width = size; Height = size;
            IsHitTestVisible = false;
            UseLayoutRounding = false;
            RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.NearestNeighbor);
            _drawing.Rect = new Rect(0, 0, size, size);
            _piece = new RowPiece(FromLayer, _ => { if (_onLayer && _shown >= 0) Show(_shown); });
            Unloaded += (_, _) => Rest();
        }

        public void SetPhase(double phase)
        {
            if (_frames is null) return;
            int count = FrameCount;
            if (_frames.Length != count) { _frames = FramesFor(_size, _stroke, _color, _dpi, count); _index = -1; _shown = -1; }
            int idx = (int)(phase * count) % count;
            if (idx < 0) idx += count;
            int px = _frames.Px;
            bool on = RowLayer.Place(_piece, this, _drawing.Rect, px, px, RowSnap.Nearest);
            if (on)
            {
                // Place has drawn the picture last shown (the piece's paint) where the piece is new or was moved.
                if (!_onLayer) { _onLayer = true; _index = -1; _drawing.ImageSource = null; }
                if (idx != _shown || !_piece.On) Show(idx);
                return;
            }
            if (_onLayer) { _onLayer = false; _shown = -1; _index = -1; }
            if (idx == _index) return;
            _index = idx;
            _drawing.ImageSource = _frames[idx];
        }

        // The spinner stops turning (hidden, unloaded, the display off): it rests at its first picture, drawn here.
        public void Rest()
        {
            _piece.Leave();
            FromLayer();
            if (_frames is not null && _index != 0) { _index = 0; _drawing.ImageSource = _frames[0]; }
        }

        // The layer no longer draws the arc: the drawing takes its picture back.
        private void FromLayer()
        {
            int idx = _shown >= 0 ? _shown : Math.Max(0, _index);
            _onLayer = false; _shown = -1;
            if (_frames is null) return;
            _index = idx % _frames.Length;
            _drawing.ImageSource = _frames[_index];
        }

        private unsafe void Show(int idx)
        {
            if (_frames is null) return;
            _shown = idx;
            int px = _frames.Px;
            fixed (byte* from = _frames.Pixels) _piece.Blit((IntPtr)(from + idx % _frames.Length * _frames.Bytes), px * 4, 0, 0, px, px);
        }

        protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
        {
            base.OnDpiChanged(oldDpi, newDpi);
            _piece.Leave(); _onLayer = false; _shown = -1;
            _dpi = 0; _frames = null; _index = -1;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            if (!(dpi > 0) || !double.IsFinite(dpi)) dpi = 1;
            if (_frames is null || _dpi != dpi)
            {
                _dpi = dpi;
                _frames = FramesFor(_size, _stroke, _color, dpi, FrameCount);
                _drawing.Rect = new Rect(0, 0, _frames.Px / dpi, _frames.Px / dpi);
                int idx = _index >= 0 ? _index % _frames.Length : 0;
                _index = idx;
                _drawing.ImageSource = _onLayer ? null : _frames[idx];
            }
            dc.DrawDrawing(_drawing);
        }

        private static Frames FramesFor(double size, double stroke, Color color, double dpi, int count)
        {
            int px = Math.Max(4, (int)Math.Ceiling(size * dpi));
            int strokeQ = Math.Max(1, (int)Math.Round(stroke * dpi * 4));
            uint argb = ((uint)color.A << 24) | ((uint)color.R << 16) | ((uint)color.G << 8) | color.B;
            var key = (px, strokeQ, argb, count);
            if (Cache.TryGetValue(key, out var frames)) return frames;
            if (Cache.Count >= 24) Cache.Clear();
            var all = new byte[count * px * px * 4];
            double radius = (size - stroke) * 0.5 * dpi;
            double halfStroke = stroke * 0.5 * dpi;
            double center = size * 0.5 * dpi;
            const double sweep = Math.PI * 0.5; // 0.25 of a full circle (UI.ShareArc(.25, ...))
            var buf = new byte[px * px * 4];
            for (int f = 0; f < count; f++)
            {
                // Matches UI.ShareArc starting at -pi/2 (12 o'clock) + clockwise rotation.
                double start = -Math.PI * 0.5 + (2 * Math.PI * f) / count;
                double end = start + sweep;
                double sx = center + radius * Math.Cos(start), sy = center + radius * Math.Sin(start);
                double ex = center + radius * Math.Cos(end), ey = center + radius * Math.Sin(end);
                double mid = start + sweep * 0.5;
                double halfSpan = sweep * 0.5;
                Array.Clear(buf);
                for (int y = 0; y < px; y++)
                {
                    double dy = (y + 0.5) - center;
                    int row = y * px * 4;
                    for (int x = 0; x < px; x++)
                    {
                        double dx = (x + 0.5) - center;
                        double distToCenter = Math.Sqrt(dx * dx + dy * dy);
                        double radial = Math.Abs(distToCenter - radius);
                        if (radial > halfStroke + 1.2) continue;
                        double angle = Math.Atan2(dy, dx);
                        double diff = angle - mid;
                        while (diff > Math.PI) diff -= 2 * Math.PI;
                        while (diff < -Math.PI) diff += 2 * Math.PI;
                        double d;
                        if (Math.Abs(diff) <= halfSpan)
                        {
                            d = radial - halfStroke;
                        }
                        else
                        {
                            double d1 = Math.Sqrt((x + 0.5 - sx) * (x + 0.5 - sx) + (y + 0.5 - sy) * (y + 0.5 - sy)) - halfStroke;
                            double d2 = Math.Sqrt((x + 0.5 - ex) * (x + 0.5 - ex) + (y + 0.5 - ey) * (y + 0.5 - ey)) - halfStroke;
                            d = Math.Min(d1, d2);
                        }
                        if (d >= 0.5) continue;
                        double cov = d <= -0.5 ? 1.0 : 0.5 - d;
                        int a = (int)Math.Round(cov * color.A);
                        if (a <= 0) continue;
                        int o = row + x * 4;
                        buf[o] = (byte)((color.B * a + 127) / 255);
                        buf[o + 1] = (byte)((color.G * a + 127) / 255);
                        buf[o + 2] = (byte)((color.R * a + 127) / 255);
                        buf[o + 3] = (byte)a;
                    }
                }
                Buffer.BlockCopy(buf, 0, all, f * buf.Length, buf.Length);
            }
            return Cache[key] = new Frames(px, count, all, dpi);
        }
    }

    // Drives the visible repeating collapsed-row animations (agent spinners, waiting pulses, ringing calls) on the row clock
    // (RowFrames) at the memory mode's MemoryPlan.AgentFrames (15, 30 or 60 a second), on the frames the bars and the scrolling
    // text also take, instead of per-element WPF RepeatBehavior.Forever AnimationClocks, which woke MediaContext at the display's
    // refresh rate. At 30 the spinner turns 12° a frame. Each frame makes the layered window compose again, so the rate is what the
    // spinners cost: 15 a second used about 3.5 points of a core less than 30, and 60 about 4 more (2026-12-10). Nothing runs
    // when nothing is visible or the display is off.
    private sealed class DrivenMotion(FrameworkElement element, Action<double> step, Action reset)
    {
        private bool _running, _watchingDisplay;
        private double _start;

        public void Attach()
        {
            element.IsVisibleChanged += (_, _) => Update();
            element.Loaded += (_, _) => { WatchDisplay(true); Update(); };
            element.Unloaded += (_, _) => { WatchDisplay(false); Update(); };
        }
        private void WatchDisplay(bool on)
        {
            if (on == _watchingDisplay) return;
            _watchingDisplay = on;
            if (on) Native.DisplayPower.Changed += Update; else Native.DisplayPower.Changed -= Update;
        }
        private void Update()
        {
            bool run = element.IsVisible && element.IsLoaded && !Native.DisplayPower.Unseen;
            if (run == _running) return;
            _running = run;
            if (run)
            {
                _start = Eased.Now;
                step(0);
                RowFrames.Start(this, Advance, static plan => plan.AgentFrames);
            }
            else
            {
                RowFrames.Stop(this);
                reset();
            }
        }
        private bool Advance(double now) { step(now - _start); return _running; }
    }

    // Where the picture's opaque part lies (relative to its size), whether it is a plate or a mark on a transparent ground, and
    // whether such a mark is dark. A plate covers most of its box (a rounded square 90% and more, a circle 79%); a mark, drawn
    // in lines, much less. Read once per picture.
    private static readonly ConditionalWeakTable<BitmapSource, Tuple<Rect, bool, bool>> s_shapes = new();
    private static (Rect Box, bool Plated, bool Dark) Shape(BitmapSource image)
    {
        if (s_shapes.TryGetValue(image, out var known)) return (known.Item1, known.Item2, known.Item3);
        var result = Tuple.Create(new Rect(0, 0, 1, 1), true, false);
        try
        {
            var source = image.Format == PixelFormats.Bgra32 || image.Format == PixelFormats.Pbgra32 ? image : new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
            int w = source.PixelWidth, h = source.PixelHeight, stride = w * 4;
            if (w > 0 && h > 0 && w <= 1024 && h <= 1024)
            {
                var pixels = new byte[stride * h];
                source.CopyPixels(pixels, stride, 0);
                int left = w, top = h, right = -1, bottom = -1, opaque = 0;
                double light = 0;
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                    {
                        int at = y * stride + x * 4, alpha = pixels[at + 3];
                        if (alpha <= 24) continue;
                        left = Math.Min(left, x); right = Math.Max(right, x); top = Math.Min(top, y); bottom = Math.Max(bottom, y);
                        if (alpha < 160) continue;
                        // Premultiplied: the color is the stored value over alpha.
                        opaque++;
                        light += (.2126 * pixels[at + 2] + .7152 * pixels[at + 1] + .0722 * pixels[at]) / alpha;
                    }
                if (right >= left && bottom >= top)
                {
                    int bw = right - left + 1, bh = bottom - top + 1;
                    bool plated = opaque >= .7 * bw * bh;
                    bool dark = opaque > 0 && light / opaque < .4;
                    result = Tuple.Create(new Rect((double)left / w, (double)top / h, (double)bw / w, (double)bh / h), plated, dark);
                }
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException or System.Runtime.InteropServices.COMException) { }
        s_shapes.AddOrUpdate(image, result);
        return (result.Item1, result.Item2, result.Item3);
    }
}
