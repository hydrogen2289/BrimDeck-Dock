using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using BrimDeck.Core;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace BrimDeck;

internal static class MusicVisuals
{
    internal static FrameworkElement Icon(string name, double size, Brush? brush = null, PanelLook? look = null)
    {
        var Look = look ?? PanelTheme.Main;
        var data = name switch
        {
            "play" => "M 7,3.5 Q 5,2.5 5,5 V 19 Q 5,21.5 7,20.5 L 20,13 Q 22,12 20,11 Z",
            "pause" => "M 5,3 H 9 Q 10,3 10,4 V 20 Q 10,21 9,21 H 5 Q 4,21 4,20 V 4 Q 4,3 5,3 Z M 15,3 H 19 Q 20,3 20,4 V 20 Q 20,21 19,21 H 15 Q 14,21 14,20 V 4 Q 14,3 15,3 Z",
            "previous" => "M 3,4 H 5 V 20 H 3 Z M 20,4 Q 21,3.4 21,5 V 19 Q 21,20.6 20,20 L 7,13 Q 5.5,12 7,11 Z",
            "next" => "M 19,4 H 21 V 20 H 19 Z M 4,4 Q 3,3.4 3,5 V 19 Q 3,20.6 4,20 L 17,13 Q 18.5,12 17,11 Z",
            "shuffle" => "M 3,6 H 6 C 10,6 14,18 18,18 H 21 M 17,14 L 21,18 L 17,22 M 3,18 H 6 C 10,18 14,6 18,6 H 21 M 17,2 L 21,6 L 17,10",
            "repeat" => "M 4,10 V 8 Q 4,5 7,5 H 20 M 16,1 L 20,5 L 16,9 M 20,14 V 16 Q 20,19 17,19 H 4 M 8,15 L 4,19 L 8,23",
            "sequential" => "M 3,5.1 H 16 V 3 L 21,6 L 16,9 V 6.9 H 3 Z M 3,17.1 H 16 V 15 L 21,18 L 16,21 V 18.9 H 3 Z",
            "like" or "liked" => "M 12,20.5 C 12,20.5 3,15 3,8.8 C 3,6 5.2,3.8 7.9,3.8 C 9.6,3.8 11.1,4.7 12,6.1 C 12.9,4.7 14.4,3.8 16.1,3.8 C 18.8,3.8 21,6 21,8.8 C 21,15 12,20.5 12,20.5 Z",
            _ => "M 9,18 V 5.5 L 20,3.3 V 16 M 9,18 A 3,3 0 1 1 3,18 A 3,3 0 1 1 9,18 M 20,16 A 3,3 0 1 1 14,16 A 3,3 0 1 1 20,16"
        };
        bool filled = name is "play" or "pause" or "previous" or "next" or "sequential" or "liked";
        var path = new Path { Data = Geometry.Parse(data), Fill = filled ? brush ?? UI.Brush(Look.Primary) : null,
            Stroke = filled ? null : brush ?? UI.Brush(Look.Secondary), StrokeThickness = 1.8, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round };
        var canvas = new Canvas { Width = 24, Height = 24 }; canvas.Children.Add(path);
        return new Viewbox { Width = size, Height = size, Child = canvas };
    }
    // The four speakers, parsed once and frozen: the icon is drawn again whenever the level crosses a third or the look changes.
    private static readonly Geometry[] SpeakerShapes = [.. new[]
    {
        " M 14.5,10 L 18.5,14 M 18.5,10 L 14.5,14",
        " M 13.5,9.5 Q 15,12 13.5,14.5",
        " M 13.5,9.5 Q 15,12 13.5,14.5 M 16.5,7.5 Q 18.5,12 16.5,16.5",
        " M 13.5,9.5 Q 15,12 13.5,14.5 M 16.5,7.5 Q 18.5,12 16.5,16.5 M 19.5,5.5 Q 22,12 19.5,18.5"
    }.Select(waves => { var shape = Geometry.Parse("M 3,9 H 6.5 L 11,5 V 19 L 6.5,15 H 3 Z" + waves); shape.Freeze(); return shape; })];
    // The player's own volume: a speaker whose right side carries one more wave for each level of three, and a cross when it
    // is silent: none up to 30%, one up to 70%, then all three.
    internal static FrameworkElement VolumeIcon(double level, double size, Brush brush, PanelLook look)
    {
        var path = new Path
        {
            Data = SpeakerShapes[level <= .001 ? 0 : level < .30 ? 1 : level < .70 ? 2 : 3], Stroke = brush, StrokeThickness = 1.8,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round
        };
        var canvas = new Canvas { Width = 24, Height = 24 }; canvas.Children.Add(path);
        return new Viewbox { Width = size, Height = size, Child = canvas };
    }
    // `under` is the artwork already on screen when the cover changes: it stays beneath the new picture so the page never
    // blinks through the placeholder, and the caller fades the new picture in over it (Tag holds the picture to animate).
    internal static Border Cover(BitmapSource? image, double size, double radius, bool outlined = false, PanelLook? look = null, BitmapSource? under = null)
    {
        var Look = look ?? PanelTheme.Main;
        double corner = Look.Corner(radius);
        var content = new Grid { Background = UI.Brush(Look.Hex("coverPlaceholder")) };
        bool keepsUnder = under is not null && image is not null && !ReferenceEquals(under, image);
        if (keepsUnder) content.Children.Add(new Image { Source = under, Stretch = Stretch.UniformToFill });
        Image? foreground = null;
        if (image is not null) { foreground = new Image { Source = image, Stretch = Stretch.UniformToFill }; content.Children.Add(foreground); }
        else content.Children.Add(Icon("music", size * .34, look: Look));
        if (outlined) content.Children.Add(new Rectangle { Stroke = UI.Brush(Look.Hex("coverOutline")), StrokeThickness = 1, RadiusX = corner, RadiusY = corner, Margin = new Thickness(.5), IsHitTestVisible = false });
        content.Clip = new RectangleGeometry(new Rect(0, 0, size, size), corner, corner);
        var border = new Border { Width = size, Height = size, CornerRadius = new CornerRadius(corner), Child = content };
        if (keepsUnder) border.Tag = foreground;
        return border;
    }
    // Takes away the picture a cover kept under its new one (Cover's `under`), once the new one has faded in.
    internal static void DropUnder(Border cover)
    {
        if (cover.Tag is Image foreground && cover.Child is Grid content && content.Children.Count > 0 && content.Children[0] is Image under && !ReferenceEquals(under, foreground))
            content.Children.Remove(under);
    }
    private sealed record CoverSample(double R, double G, double B, double Saturation, double Hue, double Light);
    private sealed class CoverFieldHolder(BitmapSource? field) { public BitmapSource? Field { get; } = field; }
    private static readonly ConditionalWeakTable<BitmapSource, CoverSample> AccentCache = new();
    private static readonly ConditionalWeakTable<BitmapSource, CoverFieldHolder> FieldCache = new();

    // The color taken from the cover, or the theme's equalizer color when there is no cover or it gives none.
    // glow: soft atmosphere tint from the same sample (natural saturation; gray covers stay gray).
    internal static Brush Accent(BitmapSource? source, PanelLook? look = null) => Accent(source, out _, out _, look);
    internal static Brush Accent(BitmapSource? source, out Color? cover, out Color? glow, PanelLook? look = null)
    {
        var Look = look ?? PanelTheme.Main;
        cover = null;
        glow = null;
        if (source is null) return UI.Brush(Look.Hex("equalizer"));
        try
        {
            if (!AccentCache.TryGetValue(source, out var sample))
            {
                var scaled = new TransformedBitmap(source, new ScaleTransform(16d / source.PixelWidth, 16d / source.PixelHeight));
                var bitmap = new FormatConvertedBitmap(scaled, PixelFormats.Bgra32, null, 0);
                var pixels = new byte[16 * 16 * 4]; bitmap.CopyPixels(pixels, 64, 0);
                double r = 0, g = 0, b = 0, weight = 0;
                for (int i = 0; i < pixels.Length; i += 4)
                {
                    double max = Math.Max(pixels[i], Math.Max(pixels[i + 1], pixels[i + 2]));
                    double min = Math.Min(pixels[i], Math.Min(pixels[i + 1], pixels[i + 2]));
                    double w = Math.Max(.12, (max - min) / 255d) * pixels[i + 3] / 255d;
                    b += pixels[i] * w; g += pixels[i + 1] * w; r += pixels[i + 2] * w; weight += w;
                }
                if (weight == 0) return UI.Brush(Look.Hex("equalizer"));
                r /= weight * 255; g /= weight * 255; b /= weight * 255;
                double maxChannel = Math.Max(r, Math.Max(g, b)), minChannel = Math.Min(r, Math.Min(g, b));
                double light = (maxChannel + minChannel) / 2, delta = maxChannel - minChannel;
                double saturation = delta == 0 ? 0 : delta / (1 - Math.Abs(2 * light - 1));
                double hue = delta == 0 ? 0 : maxChannel == r ? ((g - b) / delta + (g < b ? 6 : 0)) / 6
                    : maxChannel == g ? ((b - r) / delta + 2) / 6 : ((r - g) / delta + 4) / 6;
                sample = new CoverSample(r, g, b, saturation, hue, light);
                AccentCache.AddOrUpdate(source, sample);
            }
            bool dark = Look.Current.IsDark;
            double glowSat = Math.Min(sample.Saturation, .45), glowLight = dark ? Math.Clamp(sample.Light, .42, .62) : Math.Clamp(sample.Light, .35, .55);
            glow = PanelTheme.ToColor(ThemeColor.FromHsl(sample.Hue * 360, glowSat, glowLight));
            // Near-gray covers have no usable equalizer hue (hue 0 would become pink after the boost).
            if (sample.Saturation < .08) return UI.Brush(Look.Hex("equalizer"));
            var accent = Toned(sample.R, sample.G, sample.B, Look);
            var brush = new SolidColorBrush(accent); brush.Freeze(); cover = accent; return brush;
        }
        catch (Exception) { return UI.Brush(Look.Hex("equalizer")); }
    }
    // The cover's colours spread into a smooth 64-pixel field for the blurred-cover backdrop (MusicWashField): the cover is
    // averaged into 4x4 padded cells, upsampled into a 96x96 padded buffer, and smoothed with a 3-pass separable box blur
    // (equivalent to a Gaussian blur, zero RenderTargetBitmap/BlurEffect overhead, shared across all monitors via FieldCache).
    internal static BitmapSource? CoverField(BitmapSource cover)
    {
        if (FieldCache.TryGetValue(cover, out var cached)) return cached.Field;
        const int size = 64, grid = MusicWashField.Grid, cell = size / grid, padded = size + 2 * cell, radius = 6;
        try
        {
            // A copy about 64 pixels across is plenty to average from, whatever the cover's size.
            double scale = 64.0 / Math.Max(1, Math.Min(cover.PixelWidth, cover.PixelHeight));
            BitmapSource small = scale < 1 ? new TransformedBitmap(cover, new ScaleTransform(scale, scale)) : cover;
            var bgra = new FormatConvertedBitmap(small, PixelFormats.Bgra32, null, 0);
            int w = bgra.PixelWidth, h = bgra.PixelHeight, stride = w * 4;
            var pixels = new byte[stride * h];
            bgra.CopyPixels(pixels, stride, 0);
            var ring = MusicWashField.Padded(MusicWashField.Cells(pixels, w, h, stride));
            const int ringGrid = grid + 2;
            var a = new byte[padded * padded * 4];
            var b = new byte[padded * padded * 4];
            for (int y = 0; y < padded; y++)
            {
                int cy = Math.Min(ringGrid - 1, y / cell);
                for (int x = 0; x < padded; x++)
                {
                    int cx = Math.Min(ringGrid - 1, x / cell);
                    int src = (cy * ringGrid + cx) * 4, dst = (y * padded + x) * 4;
                    a[dst] = ring[src]; a[dst + 1] = ring[src + 1]; a[dst + 2] = ring[src + 2]; a[dst + 3] = ring[src + 3];
                }
            }
            for (int pass = 0; pass < 3; pass++)
            {
                BoxBlurH(a, b, padded, padded, radius);
                BoxBlurV(b, a, padded, padded, radius);
            }
            var cropped = new byte[size * size * 4];
            for (int y = 0; y < size; y++)
                Buffer.BlockCopy(a, ((y + cell) * padded + cell) * 4, cropped, y * size * 4, size * 4);
            var field = BitmapSource.Create(size, size, 96, 96, PixelFormats.Bgra32, null, cropped, size * 4);
            field.Freeze();
            FieldCache.AddOrUpdate(cover, new CoverFieldHolder(field));
            return field;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
    }
    private static void BoxBlurH(byte[] src, byte[] dst, int width, int height, int r)
    {
        int span = 2 * r + 1;
        for (int y = 0; y < height; y++)
        {
            int row = y * width * 4;
            int sb = 0, sg = 0, sr = 0, sa = 0;
            for (int k = -r; k <= r; k++)
            {
                int i = row + Math.Clamp(k, 0, width - 1) * 4;
                sb += src[i]; sg += src[i + 1]; sr += src[i + 2]; sa += src[i + 3];
            }
            for (int x = 0; x < width; x++)
            {
                int o = row + x * 4;
                dst[o] = (byte)((sb + r) / span); dst[o + 1] = (byte)((sg + r) / span); dst[o + 2] = (byte)((sr + r) / span); dst[o + 3] = (byte)((sa + r) / span);
                int rem = row + Math.Clamp(x - r, 0, width - 1) * 4;
                int add = row + Math.Clamp(x + r + 1, 0, width - 1) * 4;
                sb += src[add] - src[rem]; sg += src[add + 1] - src[rem + 1]; sr += src[add + 2] - src[rem + 2]; sa += src[add + 3] - src[rem + 3];
            }
        }
    }
    private static void BoxBlurV(byte[] src, byte[] dst, int width, int height, int r)
    {
        int span = 2 * r + 1, stride = width * 4;
        for (int x = 0; x < width; x++)
        {
            int col = x * 4;
            int sb = 0, sg = 0, sr = 0, sa = 0;
            for (int k = -r; k <= r; k++)
            {
                int i = Math.Clamp(k, 0, height - 1) * stride + col;
                sb += src[i]; sg += src[i + 1]; sr += src[i + 2]; sa += src[i + 3];
            }
            for (int y = 0; y < height; y++)
            {
                int o = y * stride + col;
                dst[o] = (byte)((sb + r) / span); dst[o + 1] = (byte)((sg + r) / span); dst[o + 2] = (byte)((sr + r) / span); dst[o + 3] = (byte)((sa + r) / span);
                int rem = Math.Clamp(y - r, 0, height - 1) * stride + col;
                int add = Math.Clamp(y + r + 1, 0, height - 1) * stride + col;
                sb += src[add] - src[rem]; sg += src[add + 1] - src[rem + 1]; sr += src[add + 2] - src[rem + 2]; sa += src[add + 3] - src[rem + 3];
            }
        }
    }
    // Soft radial tint of the cover's glow. Expanded keeps a left-weighted wash; collapsed fills the notch/capsule.
    internal static Brush CoverGlow(Color glow, bool dark, bool compact = false)
    {
        byte peak = (byte)(dark ? 72 : 48);
        Color At(byte alpha) => Color.FromArgb(alpha, glow.R, glow.G, glow.B);
        var brush = new RadialGradientBrush(new GradientStopCollection
        {
            new(At(peak), 0),
            new(At((byte)(peak * .55)), .45),
            new(At(0), 1),
        })
        {
            GradientOrigin = compact ? new Point(.5, .5) : new Point(.2, .35),
            Center = compact ? new Point(.5, .5) : new Point(.2, .35),
            RadiusX = compact ? 1.35 : 1.05,
            RadiusY = compact ? 2.2 : 1.2,
        };
        brush.Freeze();
        return brush;
    }
    // A picture's color (channels 0 to 1) made an accent of the panel: its hue kept, with enough saturation, and light enough on a
    // dark panel or dark enough on a light one.
    internal static Color Toned(double r, double g, double b, PanelLook Look)
    {
        double maxChannel = Math.Max(r, Math.Max(g, b)), minChannel = Math.Min(r, Math.Min(g, b));
        double light = (maxChannel + minChannel) / 2, delta = maxChannel - minChannel;
        double saturation = delta == 0 ? 0 : delta / (1 - Math.Abs(2 * light - 1));
        double hue = delta == 0 ? 0 : maxChannel == r ? ((g - b) / delta + (g < b ? 6 : 0)) / 6
            : maxChannel == g ? ((b - r) / delta + 2) / 6 : ((r - g) / delta + 4) / 6;
        bool dark = Look.Current.IsDark;
        saturation = Math.Max(.35, saturation); light = dark ? Math.Clamp(light, .62, .78) : Math.Clamp(light, .30, .42);
        double chroma = (1 - Math.Abs(2 * light - 1)) * saturation, x = chroma * (1 - Math.Abs(hue * 6 % 2 - 1)), m = light - chroma / 2;
        (r, g, b) = (hue * 6) switch
        { < 1 => (chroma, x, 0d), < 2 => (x, chroma, 0d), < 3 => (0d, chroma, x), < 4 => (0d, x, chroma), < 5 => (x, 0d, chroma), _ => (chroma, 0d, x) };
        r += m; g += m; b += m;
        return Look.Readable(Color.FromRgb((byte)(r * 255), (byte)(g * 255), (byte)(b * 255)));
    }
}

// The bars change every frame. They are redrawn into a retained drawing, so a frame costs
// only rendering; InvalidateVisual would also run layout and re-hit-test the whole window.
internal sealed class MusicEqualizer : FrameworkElement
{
    // The look of the panel this element is drawn in (PanelLook.Of); the main look outside a panel.
    private PanelLook Look => PanelLook.Of(this);
    // Without a color of its own, the secondary text color of the panel it is drawn in.
    private Brush? _color;
    public Brush Color { get => _color ?? UI.Brush(Look.Secondary); set => _color = value; }
    public bool Playing { get; set; }
    public float Peak { get; set; }
    public int Bars { get; init; } = 5;
    // Bar width in DIPs; the collapsed row scales it with its height.
    public double BarWidth { get; init; } = 3;
    private readonly (double Time, double Peak)[] _history = new (double, double)[64];
    private readonly double[] _levels = new double[CompactMusicLayout.MaximumBars];
    private readonly DrawingGroup _drawing = new();
    private Size _drawnSize;
    private int _next, _count;
    private double _time;
    public void Tick(float peak, bool playing, double seconds = 1d / 30)
    {
        Peak = float.IsFinite(peak) ? Math.Clamp(peak, 0, 1) : 0; Playing = playing;
        if (!playing)
        {
            Array.Clear(_levels); _next = _count = 0; _time = 0;
            Redraw(); return;
        }
        seconds = double.IsFinite(seconds) ? Math.Clamp(seconds, .001, .5) : 1d / 30;
        _time += seconds;
        _history[_next] = (_time, Peak); _next = (_next + 1) % _history.Length;
        _count = Math.Min(_count + 1, _history.Length);
        double low = Peak, high = Peak;
        for (int i = 0; i < _count; i++)
        {
            var sample = Previous(i);
            if (_time - sample.Time > 1.6) break;
            low = Math.Min(low, sample.Peak); high = Math.Max(high, sample.Peak);
        }
        // Expand the recent musical dynamics instead of compressing absolute
        // volume with a square root. A minimum range prevents noise amplification.
        double range = Math.Max(.0025, Math.Max(high * .25, high - low));
        for (int i = 0; i < _levels.Length; i++)
        {
            double sample = SampleAt(_time - i * .075);
            double contrast = Math.Clamp((sample - low) / range, 0, 1);
            double target = Math.Clamp(sample / .0015, 0, 1) * (.1 + .9 * Math.Pow(contrast, .8));
            double response = 1 - Math.Exp(-seconds / (target > _levels[i] ? .035 : .085));
            _levels[i] += (target - _levels[i]) * response;
        }
        Redraw();
    }
    // Bar values already computed from captured audio, leftmost first.
    public void Show(ReadOnlySpan<double> levels, bool playing)
    {
        Playing = playing;
        for (int i = 0; i < _levels.Length; i++) _levels[i] = playing && i < levels.Length ? Math.Clamp(levels[i], 0, 1) : 0;
        Redraw();
    }
    private (double Time, double Peak) Previous(int offset) => _history[(_next - 1 - offset + _history.Length) % _history.Length];
    private double SampleAt(double time)
    {
        var newer = Previous(0);
        for (int i = 0; i < _count; i++)
        {
            var older = Previous(i);
            if (older.Time <= time)
                return newer.Time == older.Time ? older.Peak : older.Peak + (newer.Peak - older.Peak) * (time - older.Time) / (newer.Time - older.Time);
            newer = older;
        }
        return 0;
    }
    public bool IsAtRest
    {
        get
        {
            int count = Math.Min(Bars, _levels.Length);
            for (int i = 0; i < count; i++) if (_levels[i] > .001) return false;
            return true;
        }
    }
    // The bars stand on device pixels with the panel's scale (UI.PixelsPerDip): by the display's DPI alone they stood on half
    // pixels at a panel scale of 150 %. Off the collapsed row they are also moved onto the pixels the element begins among
    // (PixelGrid.Of), taken when layout ends (LayoutUpdated, before the frame is drawn): an element renders inside its parents'
    // arrange, before their transforms are set. The row keeps its own alignment (CompactLine, RowLayer).
    private readonly TranslateTransform _shift = new();
    private bool _placing;
    protected override void OnRender(DrawingContext dc)
    {
        _dpi = UI.PixelsPerDip(this); Redraw(force: true);
        if (OnRowLine) { dc.DrawDrawing(_drawing); return; }
        dc.PushTransform(_shift); dc.DrawDrawing(_drawing); dc.Pop();
        if (!_placing) { _placing = true; LayoutUpdated += PlaceOnPixels; }
    }
    private void PlaceOnPixels(object? sender, EventArgs e)
    {
        LayoutUpdated -= PlaceOnPixels; _placing = false;
        if (VisualTreeHelper.GetParent(this) == null || PixelGrid.Animating(this)) return;
        var grid = PixelGrid.Of(this, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        double x = (Math.Round(grid.PhaseX) - grid.PhaseX) / grid.X, y = (Math.Round(grid.PhaseY) - grid.PhaseY) / grid.Y;
        if (_shift.X != x) _shift.X = x;
        if (_shift.Y != y) _shift.Y = y;
    }
    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi) { base.OnDpiChanged(oldDpi, newDpi); _dpi = newDpi.PixelsPerDip * UI.GetScale(this); _bars = null; _layerBars = null; InvalidateVisual(); }
    public MusicEqualizer()
    {
        // Out of the row (it is built anew, or hidden): the layer's bars go with the element.
        IsVisibleChanged += (_, _) => { if (!IsVisible && _onLayer) { _piece?.Leave(); _onLayer = false; _bars = null; } };
    }
    // The bars stand on half device pixels (EqualizerLayout): a level that moves none of them draws nothing new, and one that
    // does only moves its own rectangle in the retained drawing.
    private RectangleGeometry[]? _bars;
    private Brush? _barsColor;
    private double _dpi;
    // Whether the bars stand about the collapsed row's midline (CompactLine.Middle of their height) rather than the exact half of
    // their height: the row's equalizer does, so the bars at rest are level with the rings and the figures beside them.
    public bool OnRowLine { get; init; }
    private double Middle(double height, double dpi) => OnRowLine ? CompactLine.Middle(height, dpi) : double.NaN;
    // While the row stands still the bars are drawn by the row's layer (RowLayer), and the drawing here is empty: _onLayer.
    // _layerPixels is the element's box in device pixels as the layer takes it, _layerBars the bars last drawn there.
    private RowPiece? _piece;
    private bool _onLayer;
    private byte[]? _layerPixels;
    private Rect[]? _layerBars;
    private Color _layerColor;
    private bool ToLayer(Size size, int count, double dpi)
    {
        bool on = count > 0 && size.Width > 0 && size.Height > 0 && Color is SolidColorBrush
            && RowLayer.Place(_piece ??= new RowPiece(() => { _onLayer = false; _bars = null; Redraw(); }, _ => { if (_onLayer) PaintLayer(true); }), this, new Rect(size), 0, 0, RowSnap.Cover);
        if (!on)
        {
            // Back to the drawing, which is made again below.
            if (_onLayer) { _onLayer = false; _bars = null; }
            return false;
        }
        if (!_onLayer)
        {
            _onLayer = true; _bars = null; _layerBars = null;
            using (_drawing.Open()) { }
        }
        PaintLayer(false);
        return true;
    }
    // The bars as the drawing has them (rounded rectangles in the bars' color), into the layer; nothing when none has moved.
    private unsafe void PaintLayer(bool all)
    {
        if (_piece is not { On: true } piece || Color is not SolidColorBrush brush) return;
        var size = RenderSize;
        int count = Math.Min(Bars, _levels.Length), width = piece.Width, height = piece.Height;
        double dpi = _dpi > 0 ? _dpi : (_dpi = UI.PixelsPerDip(this)), radius = BarWidth / 2 * dpi;
        var color = brush.Color;
        if (_layerBars is null || _layerBars.Length != count) { _layerBars = new Rect[count]; all = true; }
        if (_layerPixels is null || _layerPixels.Length != width * height * 4) { _layerPixels = new byte[width * height * 4]; all = true; }
        if (color != _layerColor) { _layerColor = color; all = true; }
        bool moved = all;
        for (int i = 0; i < count; i++)
        {
            var (x, y, w, h) = EqualizerLayout.Bar(i, Bars, _levels[i], size.Width, size.Height, BarWidth, dpi, Middle(size.Height, dpi));
            var rect = new Rect(piece.FractionX + x * dpi, piece.FractionY + y * dpi, w * dpi, h * dpi);
            if (rect != _layerBars[i]) { _layerBars[i] = rect; moved = true; }
        }
        if (!moved) return;
        Array.Clear(_layerPixels);
        double alpha = color.A * Math.Clamp(brush.Opacity, 0, 1);
        Span<double> cover = width <= 512 ? stackalloc double[width] : new double[width];
        foreach (var bar in _layerBars)
        {
            if (bar.Width <= 0 || bar.Height <= 0) continue;
            // A rectangle's corners are no larger than half of it either way (RectangleGeometry).
            double rx = Math.Min(radius, bar.Width / 2), ry = Math.Min(radius, bar.Height / 2);
            int top = Math.Max(0, (int)Math.Floor(bar.Top)), bottom = Math.Min(height, (int)Math.Ceiling(bar.Bottom));
            for (int row = top; row < bottom; row++)
            {
                cover.Clear();
                int first = width, last = -1;
                // Eight lines through each row of pixels; along a line the cover is exact.
                for (int k = 0; k < 8; k++)
                {
                    double line = row + (k + .5) / 8;
                    if (line < bar.Top || line >= bar.Bottom) continue;
                    double dy = line < bar.Top + ry ? bar.Top + ry - line : line > bar.Bottom - ry ? line - (bar.Bottom - ry) : 0;
                    double inset = dy > 0 && ry > 0 ? rx * (1 - Math.Sqrt(Math.Max(0, 1 - dy / ry * (dy / ry)))) : 0;
                    double from = bar.Left + inset, to = bar.Right - inset;
                    int a = Math.Max(0, (int)Math.Floor(from)), b = Math.Min(width, (int)Math.Ceiling(to));
                    for (int px = a; px < b; px++) cover[px] += Math.Max(0, Math.Min(px + 1, to) - Math.Max(px, from)) / 8;
                    if (a < first) first = a;
                    if (b - 1 > last) last = b - 1;
                }
                for (int px = first; px <= last; px++)
                {
                    int share = (int)(Math.Min(1, cover[px]) * alpha + .5);
                    if (share <= 0) continue;
                    int at = (row * width + px) * 4;
                    _layerPixels[at] = (byte)((color.B * share + 127) / 255); _layerPixels[at + 1] = (byte)((color.G * share + 127) / 255);
                    _layerPixels[at + 2] = (byte)((color.R * share + 127) / 255); _layerPixels[at + 3] = (byte)share;
                }
            }
        }
        fixed (byte* from = _layerPixels) piece.Blit((IntPtr)from, width * 4, 0, 0, width, height);
    }
    private void Redraw(bool force = false)
    {
        var size = RenderSize;
        int count = Math.Min(Bars, _levels.Length);
        double dpi = _dpi > 0 ? _dpi : (_dpi = UI.PixelsPerDip(this));
        double radius = BarWidth / 2;
        if (ToLayer(size, count, dpi)) return;
        bool rebuild = force || _bars is null || size != _drawnSize || !ReferenceEquals(_barsColor, Color);
        if (rebuild)
        {
            _bars = new RectangleGeometry[count]; _barsColor = Color; _drawnSize = size;
            using var dc = _drawing.Open();
            for (int i = 0; i < count; i++)
            {
                var (x, y, w, h) = EqualizerLayout.Bar(i, Bars, _levels[i], size.Width, size.Height, BarWidth, dpi, Middle(size.Height, dpi));
                _bars[i] = new RectangleGeometry(new Rect(x, y, w, h), radius, radius);
                dc.DrawGeometry(Color, null, _bars[i]);
            }
            return;
        }
        for (int i = 0; i < count; i++)
        {
            var (x, y, w, h) = EqualizerLayout.Bar(i, Bars, _levels[i], size.Width, size.Height, BarWidth, dpi, Middle(size.Height, dpi));
            var rect = new Rect(x, y, w, h);
            if (_bars![i].Rect != rect) _bars[i].Rect = rect;
        }
    }
}

internal sealed class MusicMarquee : FrameworkElement
{
    // The look of the panel this element is drawn in (PanelLook.Of); the main look outside a panel.
    private PanelLook Look => PanelLook.Of(this);
    private FontWeight _weight = FontWeights.Normal;
    private Typeface _typeface => Fonts.Face(UiFontRole.Panel, _weight);
    // Width of the edge fade, and the scroll speed in DIP per second.
    internal const double Edge = 6, Speed = 24;
    private readonly TranslateTransform _shift = new();
    // The ink fade's brush moves against the text, so its fades stay at the element's edges while the text glides.
    private readonly TranslateTransform _unshift = new();
    // An edge fades only while text is hidden beyond it: none on the left before the text moves,
    // none on the right once its end is in view. The first and last characters rest unfaded.
    private readonly GradientStop _left = new(Colors.White, 0), _right = new(Colors.White, 1);
    // The same fade for the tail's own color (InkFade): its stops follow the text's clocks and offsets.
    private readonly GradientStop _tailLeft = new(Colors.White, 0), _tailRight = new(Colors.White, 1);
    private string _text = "";
    private double _fontSize = 11.5, _overflow, _fadeWidth = -1;
    private FormattedText? _formatted;
    // The scroll's cycle (MarqueeCycle), null until the text first scrolls. The rests are waited out on a timer (_turn), and the
    // text moves only while it glides, on the shared row clock (RowFrames, MemoryPlan.GlideFrames): WPF animation clocks for the
    // glide made the layered window compose at the display's refresh rate. _since is when the scroll last went on (Eased.Now),
    // NaN while it is held; _elapsed is how long the cycle had then run in all, not wrapped, so its laps can be counted
    // (MarqueeCycle.Done).
    private MarqueeCycle? _scroll;
    private PromptTimer? _turn;
    private bool _gliding;
    private double _since = double.NaN, _elapsed;
    private bool _scrolling, _running, _hovered, _rested;
    // With Laps set (the collapsed row's title), the text scrolls the memory mode's laps (MemoryPlan.ScrollLaps), counted again at
    // each turn so a change of the mode applies to a scroll under way, and then rests at its start until the
    // text changes or Replay is called; Rested starts it there. Without (the open page's lyric), it scrolls for as long as it may.
    public bool Laps { get; init; }
    public bool Rested { get => _rested; init => _rested = value; }
    // Where the middle of the text lies below the element's top: the collapsed row's title is centred on the row's midline
    // (CompactLine), each piece by the ink of its kind (CompactText), as the figures beside it are. Without one the line box is centred in
    // the height.
    public double? Middle { get; init; }
    // Raised once the laps are done, so the window can keep the text resting when the row is built again.
    public event Action? Finished;
    public MusicMarquee()
    {
        Loaded += (_, _) => UpdateAnimation();
        Unloaded += (_, _) => { _hovered = false; ResetAnimation(); KaraokeOffLayer(); _karaokeBmp = null; _baseBmp = null; _karaokeMask = null; _karaokePaintedX = double.NaN; };
        IsVisibleChanged += (_, _) => { if (!IsVisible) { KaraokeOffLayer(); _linePicture?.Off(); } UpdateAnimation(); };
        MouseEnter += (_, _) => { _hovered = true; UpdateAnimation(); };
        MouseLeave += (_, _) => { _hovered = false; UpdateAnimation(); };
    }
    public string Text
    {
        get => _text;
        set { if (_text == value) return; _text = value; ResetText(); AutomationProperties.SetName(this, value); }
    }
    // For screen readers: the whole line as text, however much of it shows. The open page's title reads with its own name
    // ("Title ..." and the artist merged into the line); every other line reads as it is drawn.
    public string AccessibleName { get; init; } = "";
    internal string Reading => AccessibleName.Length > 0 ? AccessibleName : _text + Tail;
    protected override AutomationPeer OnCreateAutomationPeer() => new DrawnPeer(this, AutomationControlType.Text, () => Reading);
    public double FontSize
    {
        get => _fontSize;
        set { if (_fontSize == value) return; _fontSize = value; ResetText(); }
    }
    // The open page's title is semibold; the collapsed row and the lyrics are regular.
    public FontWeight FontWeight { init => _weight = value; }
    // A second run after the text in its own size and color: the merged title of a short page ("title · artist"). It scrolls with
    // the text as one line. Over a gradient or scan lines (InkFade) it fades at its ends like the text, in its own color, so it
    // is the same color whether the line fits or scrolls.
    public string Tail { get; init; } = "";
    public double TailFontSize { get; init; }
    public Brush? TailForeground { get; init; }
    // Whether the text overhangs the room it was last drawn in: the window shows the whole title in a tooltip then.
    public bool Overflows => _overflow > 0;
    public bool CenterWhenFits { get; init; } = true;
    // The edge fade's width; the collapsed row scales it with its height. The scroll speed does not change.
    public double EdgeWidth { get; init; } = Edge;
    // False when the region is too narrow for a meaningful stretch of text: the text then rests at its start, cut at the edge.
    public bool ScrollAllowed { get; init; } = true;
    // The open page's current lyric may wrap (2–3 rows) instead of scrolling; karaoke still sweeps each character.
    public bool Wrap { get; init; }
    public int WrapLines { get; init; } = 2;
    // How much of the width each wrapped row leaves free at its right, from the first row: the row beside the equalizer at the
    // top right of the column layout keeps clear of it, and the rows under it have the whole width.
    private double[]? _rowInsets;
    public double[]? RowInsets
    {
        get => _rowInsets;
        set
        {
            if (_rowInsets is null ? value is null : value is not null && _rowInsets.SequenceEqual(value)) return;
            _rowInsets = value; ResetText();
        }
    }
    // The width the text was wrapped at (Format), so it is wrapped again only at another width, and the width the draw under way
    // has: the drawing child renders during this element's arrange, before this element's own width is set, so the first draw
    // of a new line wrapped it at no width at all and the line ran on in one row past the window.
    private double _wrapWidth = -1, _drawWidth;
    private void WrapAt(FormattedText text, double width)
    {
        text.MaxTextWidth = width;
        text.MaxLineCount = Math.Max(1, WrapLines);
        text.Trimming = TextTrimming.WordEllipsis;
        if (_rowInsets is { Length: > 0 } insets && insets.Any(inset => inset > 0))
            text.SetMaxTextWidths([.. Enumerable.Range(0, Math.Max(1, WrapLines)).Select(row => Math.Max(1, width - insets[Math.Min(row, insets.Length - 1)]))]);
    }
    // How tall the wrapped line is at `width` (capped by WrapLines), so the lyrics host can sit tight above the next line.
    // Reuses the laid-out FormattedText so Draw() does not run DirectWrite shaping a second time at the same width.
    public double MeasureWrapHeight(double width)
    {
        if (!Wrap || width <= 0 || Text.Length == 0) return 0;
        if (_formatted is null || _formattedFont != Fonts.Version || Math.Abs(_wrapWidth - width) > .5)
        {
            _drawWidth = width;
            _formattedFont = Fonts.Version;
            _formatted = Format();
        }
        return _formatted.Height;
    }
    // Without a color of its own, the primary text color of the panel it is drawn in.
    private Brush? _foreground;
    public Brush Foreground
    {
        get => _foreground ?? UI.Brush(Look.Primary);
        set
        {
            if (ReferenceEquals(_foreground, value)) return;
            _foreground = value; _karaokeFaded = null; _karaokeColor = null;
            // The cached text carries the old brush, and with InkFade so do the faded ends: both are made again on the next draw.
            _formatted = null; _faded = false; _drawnFirst = -1; _drawnRow = -1; _karaokeMask = null; _karaokePaintedX = double.NaN;
            if (_inkFade) _fadeWidth = -1;
            Painter.InvalidateVisual();
        }
    }
    // With a backdrop, the text is drawn by a child that re-enables ClearType below this element's clip, and the edge fades are
    // drawn over the text in the backdrop color instead of an opacity mask. A clip or a mask on the drawing element forces grayscale.
    public Color? Backdrop
    {
        get => _backdrop;
        init
        {
            _backdrop = value;
            if (value is not { } color) return;
            _left.Color = _right.Color = Color.FromArgb(0, color.R, color.G, color.B);
            _glyphs = new Glyphs(this);
            AddVisualChild(_glyphs); ClipToBounds = true;
        }
    }
    private readonly Color? _backdrop;
    // Over a surface with a gradient or scan lines no single color can paint the fades, so the text itself fades: its brush is
    // the foreground with transparent ends. The text is still drawn by the child, with no opacity mask and no intermediate
    // layer, which a mask would need on every frame of the scroll.
    private readonly bool _inkFade;
    public bool InkFade
    {
        get => _inkFade;
        init
        {
            if (!value || _glyphs is not null) return;
            _inkFade = true;
            _glyphs = new Glyphs(this);
            AddVisualChild(_glyphs); ClipToBounds = true;
        }
    }
    private Brush? _ink;
    private readonly Glyphs? _glyphs;
    private Brush? _fade;
    private UIElement Painter => _glyphs ?? (UIElement)this;
    private sealed class Glyphs(MusicMarquee owner) : RasterTextElement
    {
        protected override void OnRender(DrawingContext dc) => owner.Render(dc, RenderSize);
    }
    protected override int VisualChildrenCount => _glyphs is null ? 0 : 1;
    protected override Visual GetVisualChild(int index) => _glyphs ?? throw new ArgumentOutOfRangeException(nameof(index));
    protected override Size MeasureOverride(Size availableSize) { _glyphs?.Measure(availableSize); return default; }
    protected override Size ArrangeOverride(Size finalSize) { _glyphs?.Arrange(new Rect(finalSize)); return finalSize; }
    // The layout's clip of a title clipped to its bounds and to a slot narrower than it is a CombinedGeometry, which WPF combined
    // afresh whenever the title's bounds were worked out: every frame while it scrolls. Made into one stream geometry as the layout
    // gives it (StreamedGeometry); the clip is the same.
    protected override Geometry? GetLayoutClip(Size layoutSlotSize)
    {
        var clip = base.GetLayoutClip(layoutSlotSize);
        return clip is CombinedGeometry ? StreamedGeometry.From(clip) : clip;
    }
    private Brush? _tailInk;
    // The line's words and how far it is sung (Karaoke): the part still to come is drawn faded below the line's color, and the
    // sweep between the two crosses each character from left to right as it is sung (SoftEdge). The player reports
    // four times a second; the sweep is carried on between the reports on frames of its own, at the rate of the word being sung
    // (LyricSweep), and rests where that word ends.
    private IReadOnlyList<LyricWord>? _words;
    private LyricSweep _karaoke;
    // Whether the cached text carries the colors of a sweep the last draw left on it.
    private bool _faded;
    // The sung position the line is drawn at, the time (Eased.Now) it was last stepped, and whether it has a position yet.
    private double _sweep, _sweepAt;
    private bool _sweepReady;
    // A jump of more than this many characters shows at once instead of easing to it: a new line, or a seek.
    private const double Jump = 2;
    // The sweep crosses a character from left to right: its edge is a short gradient, this share of the font size wide, from the
    // line's own color behind it to the faded color ahead, so a character being sung is lit on its left and faded on its right.
    private const double SoftEdge = .35;
    // The left edge of each character of Text as the line is laid out, and the line's end (Edges).
    // For wrapped lines, per-character right edges and row spans (1..WrapLines) let the sweep move via _sweepShift alone
    // across each row without calling InvalidateVisual() or re-shaping DirectWrite on every frame.
    private double[]? _edges, _charRights;
    private (int Start, int End, double MinLeft, double MaxRight)[]? _wrapRows;
    // The sweep's edge (SweepBrush): a gradient from the line's color to the faded color, one SoftEdge wide, that pads both ways,
    // so it lights everything behind it and fades everything ahead. It is drawn on the characters from the first one the edge
    // touches to the line's end, and moved along the line by _sweepShift. Moving a brush the drawing already holds is passed
    // to the compositor alone: the text is not laid out or drawn again on each frame, only when the first lit-up character
    // changes, and only over a fading surface (InkFade), whose lit part keeps the ink brush with its fading ends.
    private LinearGradientBrush? _sweepBrush;
    private readonly TranslateTransform _sweepShift = new();
    private Color? _sweepColor, _sweepFaded;
    private double _sweepSoft = double.NaN;
    // Where the line starts in the drawing and the first character (or wrapped row) drawn with the sweep's brush.
    private double _drawnOrigin, _drawnScale = 1, _compactWidth = -1;
    private int _drawnFirst = -1, _drawnRow = -1;
    private bool IsCompactSingleLine => Middle is not null && !Wrap && Tail.Length == 0;
    // Direct WriteableBitmap karaoke path for compact single-line lyrics (solid foreground, with or without InkFade):
    // rasterizes glyph coverage once per line and updates only the narrow horizontal pixel band that moved on each sweep
    // or marquee scroll tick (zero OpacityMask, zero InvalidateVisual per character, zero per-frame allocations).
    private CompactText.KaraokeMask? _karaokeMask;
    private WriteableBitmap? _karaokeBmp;
    private double _karaokePaintedX = double.NaN;
    private double _karaokeShiftX = double.NaN, _karaokeLeftOff = double.NaN, _karaokeRightOff = double.NaN;
    private bool CanUseKaraokeBitmap => IsCompactSingleLine && Foreground is SolidColorBrush && (_ink is null || _inkFade);
    // While the row stands still, the sweep is drawn by the row's layer (RowLayer): _karaokeOnLayer. The line changes hands
    // without either side drawing anything new at that moment, as two pictures of see-through words lying over each other
    // for a frame, or neither for a frame, show as a flicker. When the layer takes the line, WPF goes on showing the picture
    // as it stood then (_baseBmp, which no frame of the sweep changes any more), and the layer draws over it only what the
    // sweep has added since (Lift): nothing at first. When the layer gives the line up, WPF draws the picture as it stands
    // now, and the layer's part is cleared once that frame is on the screen (RowLayer.LeavingFrame). Another line, a picture
    // painted anew or a sweep that goes back is WPF's to show first (_layerRenew), and the layer takes it after.
    // A line that fits is the bitmap's own rectangle. A line wider than its room (_layerWindow) is the room's rectangle: both
    // pictures are sampled where the scroll has them, between pixels while it glides as WPF samples the one it draws, and
    // with the ends faded as the backdrop's fades over the text leave them.
    // Not for a line whose words still to come are solid (high contrast), which would have to be replaced and not added to,
    // nor for a line whose faded ends are part of the picture and move with the scroll (_inkFade): WPF draws those.
    private RowPiece? _karaokePiece;
    private bool _karaokeOnLayer, _layerWindow, _layerStale, _layerRenew;
    private byte[]? _layerPixels;
    // The words (their coverage) the layer's picture was made from.
    private byte[]? _layerWords;
    // The picture as it stood when the layer took the line, which WPF draws meanwhile, and where the sweep stood in it.
    private WriteableBitmap? _baseBmp;
    private double _baseEdge;
    // The scroll's values as the cycle gives them: what the pictures and the layer are made from.
    private double _shiftX, _unshiftX, _leftOff, _rightOff = 1;
    private void SetScroll(double shift, double unshift, double left, double right)
    {
        if (shift != _shiftX || left != _leftOff || right != _rightOff) _layerStale = true;
        _shiftX = shift; _unshiftX = unshift; _leftOff = left; _rightOff = right;
        _shift.X = shift; _unshift.X = unshift;
        _left.Offset = _tailLeft.Offset = left; _right.Offset = _tailRight.Offset = right;
    }
    // Whether the layer shows the sweep now; a change either way has this element drawn again (redraw).
    private bool KaraokeOnLayer(CompactText.KaraokeMask mask, bool redraw)
    {
        bool windowed = _fadeWidth > 0;
        Color lit = InkColor, faded = FadedColor(lit);
        bool fits = lit.A == 255 && faded.A < 255 && faded.R == lit.R && faded.G == lit.G && faded.B == lit.B && !(windowed && _inkFade)
            && _karaokeBmp is { } bmp && bmp.PixelWidth == mask.Width && bmp.PixelHeight == mask.Height
            && (windowed ? _glyphs is not null && _drawWidth > 0 : _shiftX == 0 && (_glyphs is not null || new Rect(_clipSize).Contains(mask.Destination)));
#if MEM_BENCH
        if (!fits) RowLayer.Note("MusicMarquee", $"ink {lit.A} faded {faded.A} fade {_fadeWidth:0.#} shift {_shiftX:0.#} glyphs {_glyphs is not null} clip {_clipSize} dest {mask.Destination}");
#endif
        bool was = _karaokeOnLayer;
        if (was && (!fits || _layerRenew || _layerWindow != windowed || !ReferenceEquals(_layerWords, mask.Coverage))) { _karaokePiece?.Leave(); _karaokeOnLayer = false; }
        _layerWords = mask.Coverage; _layerRenew = false;
        if (fits) _layerWindow = windowed;
        bool on = fits && RowLayer.Place(_karaokePiece ??= new RowPiece(KaraokeLost, _ => { if (_karaokeOnLayer) LayerAll(); }), Painter,
            windowed ? new Rect(0, mask.Destination.Y, _drawWidth, mask.Destination.Height) : mask.Destination, mask.Width, mask.Height, windowed ? RowSnap.Cover : RowSnap.Whole);
        // The rows of the room's rectangle are the bitmap's rows, or the line is WPF's.
        if (on && windowed && (_karaokePiece!.Height != mask.Height || _karaokePiece.FractionY > .02)) { _karaokePiece.Cancel(); on = false; }
        bool kept = on && _karaokeOnLayer;
        _karaokeOnLayer = on;
        if (on && !kept) { TakeBase(); LayerAll(); }
        else if (on && _layerStale) LayerAll();
        if (on == was && kept == on) return on;
        if (redraw) Painter.InvalidateVisual();
        return on;
    }
    // The layer gave the sweep up (the row is about to move): WPF draws the line again as it stands now.
    private void KaraokeLost()
    {
        if (!_karaokeOnLayer) return;
        _karaokeOnLayer = false; Painter.InvalidateVisual();
    }
    // The picture is gone from here (no words, another way of drawing, the element out of the row).
    private void KaraokeOffLayer()
    {
        _karaokePiece?.Leave();
        _karaokeOnLayer = false;
    }
    // The picture as it stands is what WPF shows from now on.
    private unsafe void TakeBase()
    {
        if (_karaokeBmp is not { } bmp) return;
        if (_baseBmp is null || _baseBmp.PixelWidth != bmp.PixelWidth || _baseBmp.PixelHeight != bmp.PixelHeight || _baseBmp.DpiX != bmp.DpiX || _baseBmp.DpiY != bmp.DpiY)
            _baseBmp = new WriteableBitmap(bmp.PixelWidth, bmp.PixelHeight, bmp.DpiX, bmp.DpiY, PixelFormats.Pbgra32, null);
        long bytes = (long)bmp.BackBufferStride * bmp.PixelHeight;
        _baseBmp.Lock();
        try
        {
            Buffer.MemoryCopy((void*)bmp.BackBuffer, (void*)_baseBmp.BackBuffer, bytes, bytes);
            _baseBmp.AddDirtyRect(new Int32Rect(0, 0, bmp.PixelWidth, bmp.PixelHeight));
        }
        finally { _baseBmp.Unlock(); }
        _baseEdge = _karaokePaintedX;
    }
    // Columns x0 to x1 of the lyric's picture changed: what the layer shows of them follows.
    private void CopyKaraoke(int x0, int x1)
    {
        // The whole rectangle is made again once the scroll has moved (Place); until then only where these columns lie in it.
        if (!_karaokeOnLayer || _layerStale || _karaokePiece is not { On: true } piece || _karaokeMask is not { } mask) return;
        int whole = _layerWindow ? (int)Math.Floor(mask.OriginLeftPx + _shiftX * mask.ScaleX + piece.FractionX + 1e-4) : 0;
        LayerColumns(x0 + whole, x1 + whole + (_layerWindow ? 1 : 0));
    }
    // The whole of what the sweep has added, to the layer.
    private void LayerAll()
    {
        if (_karaokePiece is not { On: true } piece || _karaokeMask is null || _baseBmp is null) return;
        _layerStale = false;
        LayerColumns(0, piece.Width, all: true);
    }
    // Columns dx0 to dx1 of the layer's rectangle, from the bitmap where the scroll has it. Between pixels each column is the
    // two of the bitmap it lies over, by the share of each, which is how WPF draws a picture that is moved by part of a pixel.
    // The layer takes only what the picture has gained over the one WPF draws underneath (Lift).
    private unsafe void LayerColumns(int dx0, int dx1, bool all = false)
    {
        if (_karaokePiece is not { On: true } piece || _karaokeBmp is not { } bmp || _karaokeMask is not { } mask) return;
        if (_baseBmp is not { } under || under.PixelWidth != bmp.PixelWidth || under.PixelHeight != bmp.PixelHeight) return;
        int pw = piece.Width, ph = piece.Height, sw = bmp.PixelWidth, rows = Math.Min(ph, bmp.PixelHeight);
        if (pw <= 0 || ph <= 0) return;
        if (_layerPixels is null || _layerPixels.Length != pw * ph * 4) { _layerPixels = new byte[pw * ph * 4]; all = true; }
        if (all) { dx0 = 0; dx1 = pw; }
        dx0 = Math.Max(0, dx0); dx1 = Math.Min(pw, dx1);
        if (dx1 <= dx0) return;
        double off = _layerWindow ? mask.OriginLeftPx + _shiftX * mask.ScaleX + piece.FractionX : 0;
        int whole = (int)Math.Floor(off + 1e-4);
        // The share of the column to the left, in 256ths.
        int share = Math.Clamp((int)Math.Round((off - whole) * 256), 0, 255);
        bool fade = _layerWindow && !_inkFade && _fadeWidth > 0;
        double fw = _fadeWidth, leftEnd = _leftOff * fw, rightStart = _rightOff * fw, invScale = 1 / mask.ScaleX, fraction = piece.FractionX;
        byte* sung = (byte*)bmp.BackBuffer, come = (byte*)under.BackBuffer;
        int stride = bmp.BackBufferStride, comeStride = under.BackBufferStride;
        byte* k = stackalloc byte[4], f = stackalloc byte[4];
        fixed (byte* pixels = _layerPixels)
        {
            for (int dx = dx0; dx < dx1; dx++)
            {
                int i1 = dx - whole, i0 = i1 - 1, edge = 256;
                if (fade)
                {
                    double vx = (dx - fraction) * invScale;
                    double left = vx <= 0 || vx >= fw ? 0 : vx < leftEnd ? vx / leftEnd : vx > rightStart ? (fw - vx) / Math.Max(1e-4, fw - rightStart) : 1;
                    edge = (int)(left * 256 + .5);
                }
                bool in1 = (uint)i1 < (uint)sw, in0 = share > 0 && (uint)i0 < (uint)sw;
                if (edge == 0 || !in1 && !in0)
                {
                    for (int y = 0; y < ph; y++) *(uint*)(pixels + (y * pw + dx) * 4) = 0;
                    continue;
                }
                bool plain = share == 0 && edge == 256;
                for (int y = 0; y < rows; y++)
                {
                    byte* to = pixels + (y * pw + dx) * 4, a = sung + y * stride + i1 * 4, b = come + y * comeStride + i1 * 4;
                    if (plain) { Lift(a, b, to); continue; }
                    Sample(a, in1, in0, share, edge, k); Sample(b, in1, in0, share, edge, f);
                    Lift(k, f, to);
                }
                for (int y = rows; y < ph; y++) *(uint*)(pixels + (y * pw + dx) * 4) = 0;
            }
            piece.Blit((IntPtr)pixels, pw * 4, dx0, 0, dx1 - dx0, ph);
        }
    }
    // A pixel of a picture moved right by share 256ths of a pixel and dimmed to edge 256ths: at is the pixel it starts in, the
    // one before it joins by the share.
    private static unsafe void Sample(byte* at, bool here, bool before, int share, int edge, byte* to)
    {
        for (int c = 0; c < 4; c++)
        {
            int value = ((here ? at[c] * (256 - share) : 0) + (before ? at[c - 4] * share : 0) + 128) >> 8;
            to[c] = (byte)(edge == 256 ? value : (value * edge + 128) >> 8);
        }
    }
    // What drawn over the pixel WPF shows gives the pixel as it is now (both with their color already multiplied by how solid
    // they are): as solid as it takes to cover what the other leaves open, in the color that is missing. Nothing where the
    // two are the same, which is everywhere the sweep has not passed since the layer took the line.
    private static unsafe void Lift(byte* sung, byte* come, byte* to)
    {
        int ka = sung[3], fa = come[3];
        if (ka <= fa || fa >= 255) { *(uint*)to = 0; return; }
        int la = ((ka - fa) * 255 + (255 - fa) / 2) / (255 - fa), keep = 255 - la;
        for (int c = 0; c < 3; c++) to[c] = (byte)Math.Clamp(sung[c] - (keep * come[c] + 127) / 255, 0, la);
        to[3] = (byte)la;
    }
    private RectangleGeometry? _clipRect;
    private Size _clipSize;
    // True once the eased sweep has converged on the latest target (lets KaraokeFrame unhook during interludes/rests).
    public bool SweepSettled => _sweepReady && Math.Abs(_sweep - _karaoke.Sung) < .002;
    // Every frame the window samples the player's continuous position and hands the target here. The drawn position eases
    // toward it with a first-order low-pass (KaraokeTracker in the reference): the time constant is a quarter of the word
    // being sung, bounded to 40-200 ms, so a coarse or jittering player report never jerks the highlight. A seek or a new
    // line moves at once; a pause holds where it stands.
    public void Karaoke(IReadOnlyList<LyricWord>? words, LyricSweep sweep)
    {
        bool same = ReferenceEquals(words, _words);
        double now = Eased.Now;
        if (!same || !_sweepReady || Math.Abs(sweep.Sung - _sweep) > Jump)
        {
            // A new line, a seek, or the first sample: show the target at once. There is nothing to ease from.
            _words = words; _karaoke = sweep; _sweep = sweep.Sung; _sweepAt = now; _sweepReady = true;
            Painter.InvalidateVisual();
            return;
        }
        bool changed = sweep.Sung != _karaoke.Sung || sweep.Rate != _karaoke.Rate;
        _words = words; _karaoke = sweep;
        double dt = Math.Clamp(now - _sweepAt, 0, .25); _sweepAt = now;
        // Rate is characters per second; one character therefore takes 1/Rate second. Its quarter, clamped, is the ease.
        double tau = sweep.Rate > 0 ? Math.Clamp(.25 / sweep.Rate, .04, .2) : .08;
        double eased = _sweep + (sweep.Sung - _sweep) * (1 - Math.Exp(-dt / tau));
        if (Math.Abs(eased - sweep.Sung) < .002) eased = sweep.Sung;
        if (changed || eased != _sweep) { _sweep = eased; MoveSweep(); }
    }
    // Carries the drawn sweep to _sweep: by moving its brush while the same characters (or wrapped row) take it,
    // by drawing the line again otherwise.
    private void MoveSweep()
    {
        int total = Text.Length;
        if (Wrap)
        {
            if (!_faded || _formatted is null || _edges is not { } we || _charRights is not { } wr || _wrapRows is not { Length: > 0 } rows || we.Length != total + 1 || _drawnRow < 0)
            { Painter.InvalidateVisual(); return; }
            var (row, wrapFrom) = WrapSweepAt(we, wr, rows);
            if (row != _drawnRow) { Painter.InvalidateVisual(); return; }
            PlaceSweep(wrapFrom);
            return;
        }
        if (!_faded || (_formatted is null && _compactWidth < 0) || _edges is not { } edges || edges.Length != total + 1 || _drawnFirst < 0) { Painter.InvalidateVisual(); return; }
        var (first, from) = SweepAt(edges);
        if (_karaokeMask is null && LitByInk && first != _drawnFirst) { Painter.InvalidateVisual(); return; }
        PlaceSweep(from);
    }
    private (int Row, double From) WrapSweepAt(double[] edges, double[] rights, (int Start, int End, double MinLeft, double MaxRight)[] rows)
    {
        int total = edges.Length - 1;
        double sung = Math.Clamp(_sweep, 0, total), soft = SweepSoft;
        if (sung >= total) return (rows.Length - 1, rows[^1].MaxRight + soft);
        int front = Math.Min((int)Math.Floor(sung), total - 1);
        if (front > 0 && char.IsLowSurrogate(Text[front])) front--;
        int after = front + 1;
        if (after < total && char.IsLowSurrogate(Text[after])) after++;
        int r = 0;
        while (r + 1 < rows.Length && front >= rows[r].End) r++;
        var row = rows[r];
        double left = edges[front], right = rights[front];
        if (right <= left) right = left + Math.Max(1, FontSize * .45);
        double rowLen = Math.Max(1, row.End - row.Start);
        double at = left + Math.Clamp((sung - front) / Math.Max(1, after - front), 0, 1) * (right - left)
            + soft * ((sung - row.Start) / rowLen - .5);
        return (r, at - soft / 2);
    }
    // The first character the sweep's edge touches (the line's length once it has passed the end) and where the edge starts,
    // from the start of the line.
    private (int First, double From) SweepAt(double[] edges)
    {
        int total = edges.Length - 1;
        double sung = Math.Clamp(_sweep, 0, total), soft = SweepSoft;
        int front = Math.Min((int)Math.Floor(sung), total - 1);
        // Where the sweep stands: as far into the character being sung as it is sung. Over the line the edge moves a little
        // further, from wholly before the first character to wholly past the last, so the line starts all faded and ends all lit.
        double at = edges[front] + (sung - front) * (edges[front + 1] - edges[front]) + soft * (sung / total - .5);
        double from = at - soft / 2;
        int first = 0;
        while (first < total && edges[first + 1] <= from) first++;
        // A range may not cut a surrogate pair in two, or the pair is drawn as two broken halves.
        if (first > 0 && first < total && char.IsLowSurrogate(Text[first])) first--;
        return (first, from);
    }
    private double SweepSoft => Math.Max(1, FontSize * SoftEdge);
    // Moves the edge to start at from, on whole device pixels: a smaller step is not seen and would only make the compositor
    // draw the line again.
    private void PlaceSweep(double from)
    {
        double x = Math.Round((_drawnOrigin + from) * _drawnScale) / _drawnScale;
        if (_karaokeMask is { } mask && _karaokeBmp is not null)
        {
            PaintKaraokeBand(mask, x, full: false, frame: true);
            return;
        }
        if (_sweepShift.X == x) return;
        _sweepShift.X = x;
        // On the layer the line is drawn again there; a line WPF draws goes to the layer once it may.
        if (PanelLayer && !_layerPaused && _lineDrawing is not null) LinePicture.Show();
    }

    // frame: a frame of the sweep, not a draw of this element (which asks the layer itself).
    private unsafe void PaintKaraokeBand(CompactText.KaraokeMask mask, double sweepDipX, bool full, bool frame = false)
    {
        if (_karaokeBmp is not { } bmp) return;
        double edgePx = sweepDipX * mask.ScaleX - mask.OriginLeftPx;
        double softPx = Math.Max(1.0, SweepSoft * mask.ScaleX);
        // The layer only adds to the picture WPF shows: one painted anew, or a sweep that went back, is WPF's to show first.
        if (_karaokeOnLayer && (full || double.IsNaN(_karaokePaintedX) || edgePx < _baseEdge - .5)) _layerRenew = true;
        // On a frame of the sweep the layer takes the picture, or gives it back.
        if (frame && !full && !double.IsNaN(_karaokePaintedX)) KaraokeOnLayer(mask, redraw: true);
        if (!full && Math.Abs(edgePx - _karaokePaintedX) < 0.25) return;
        int w = mask.Width, h = mask.Height;
        int x0, x1;
        if (full || double.IsNaN(_karaokePaintedX))
        {
            x0 = 0; x1 = w;
        }
        else
        {
            double lo = Math.Min(_karaokePaintedX, edgePx) - 2;
            double hi = Math.Max(_karaokePaintedX, edgePx) + softPx + 2;
            x0 = Math.Clamp((int)Math.Floor(lo), 0, w);
            x1 = Math.Clamp((int)Math.Ceiling(hi), 0, w);
            if (x0 >= x1) { _karaokePaintedX = edgePx; return; }
        }
        _karaokePaintedX = edgePx;
        if (full) { _karaokeShiftX = _shiftX; _karaokeLeftOff = _leftOff; _karaokeRightOff = _rightOff; }
        PaintKaraokeColumns(bmp, mask, edgePx, softPx, x0, x1, -1, -1);
    }

    private void PaintKaraokeScrollEdges(CompactText.KaraokeMask mask)
    {
        if (_karaokeBmp is not { } bmp || !_inkFade || _fadeWidth <= 0 || double.IsNaN(_karaokePaintedX)) return;
        double shiftX = _shiftX, leftOff = _leftOff, rightOff = _rightOff;
        if (shiftX == _karaokeShiftX && leftOff == _karaokeLeftOff && rightOff == _karaokeRightOff) return;
        int w = mask.Width;
        double softPx = Math.Max(1.0, SweepSoft * mask.ScaleX);
        if (double.IsNaN(_karaokeShiftX) || Math.Abs(shiftX - _karaokeShiftX) > EdgeWidth * 2)
        {
            _karaokeShiftX = shiftX; _karaokeLeftOff = leftOff; _karaokeRightOff = rightOff;
            PaintKaraokeColumns(bmp, mask, _karaokePaintedX, softPx, 0, w, -1, -1);
            return;
        }
        double scale = mask.ScaleX, origin = mask.OriginLeftPx, fw = _fadeWidth;
        double oldLeft0 = -_karaokeShiftX * scale - origin;
        double newLeft0 = -shiftX * scale - origin;
        double oldLeft1 = (_karaokeLeftOff * fw - _karaokeShiftX) * scale - origin;
        double newLeft1 = (leftOff * fw - shiftX) * scale - origin;
        int lx0 = Math.Clamp((int)Math.Floor(Math.Min(oldLeft0, newLeft0)) - 2, 0, w);
        int lx1 = Math.Clamp((int)Math.Ceiling(Math.Max(oldLeft1, newLeft1)) + 2, 0, w);

        double oldRight0 = (_karaokeRightOff * fw - _karaokeShiftX) * scale - origin;
        double newRight0 = (rightOff * fw - shiftX) * scale - origin;
        double oldRight1 = (fw - _karaokeShiftX) * scale - origin;
        double newRight1 = (fw - shiftX) * scale - origin;
        int rx0 = Math.Clamp((int)Math.Floor(Math.Min(oldRight0, newRight0)) - 2, 0, w);
        int rx1 = Math.Clamp((int)Math.Ceiling(Math.Max(oldRight1, newRight1)) + 2, 0, w);

        _karaokeShiftX = shiftX; _karaokeLeftOff = leftOff; _karaokeRightOff = rightOff;
        if (lx1 >= rx0 && lx0 < lx1 && rx0 < rx1) { lx1 = Math.Max(lx1, rx1); rx0 = rx1 = -1; }
        PaintKaraokeColumns(bmp, mask, _karaokePaintedX, softPx, lx0, lx1, rx0, rx1);
    }

    private unsafe void PaintKaraokeColumns(WriteableBitmap bmp, CompactText.KaraokeMask mask, double edgePx, double softPx, int ax0, int ax1, int bx0, int bx1)
    {
        bool hasA = ax0 >= 0 && ax1 > ax0;
        bool hasB = bx0 >= 0 && bx1 > bx0;
        if (!hasA && !hasB) return;
        int w = mask.Width, h = mask.Height;
        Color lit = InkColor, faded = FadedColor(lit);
        byte[] cov = mask.Coverage;
        double invSoft = 1.0 / softPx;
        bool edgeFade = _inkFade && _fadeWidth > 0;
        double fw = _fadeWidth, shiftX = _shiftX, invScaleX = 1.0 / mask.ScaleX, originPx = mask.OriginLeftPx;
        double leftEnd = _leftOff * fw, rightStart = _rightOff * fw;
        double invLeft = leftEnd > 1e-4 ? 1.0 / leftEnd : 0;
        double rightSpan = fw - rightStart;
        double invRight = rightSpan > 1e-4 ? 1.0 / rightSpan : 0;

        bmp.Lock();
        try
        {
            byte* basePtr = (byte*)bmp.BackBuffer;
            int stride = bmp.BackBufferStride;
            void PaintRange(int rx0, int rx1)
            {
                for (int x = rx0; x < rx1; x++)
                {
                    double edgeA = 1.0;
                    if (edgeFade)
                    {
                        double vx = (originPx + x) * invScaleX + shiftX;
                        if (vx <= 0 || vx >= fw) edgeA = 0.0;
                        else if (vx < leftEnd) edgeA = vx * invLeft;
                        else if (vx > rightStart) edgeA = (fw - vx) * invRight;
                    }
                    int dstOff = x * 4;
                    if (edgeA <= 0.0)
                    {
                        for (int y = 0; y < h; y++) *(uint*)(basePtr + y * stride + dstOff) = 0;
                        continue;
                    }
                    double t = Math.Clamp((x - edgePx) * invSoft, 0.0, 1.0);
                    int r = (int)(lit.R + (faded.R - lit.R) * t + 0.5);
                    int g = (int)(lit.G + (faded.G - lit.G) * t + 0.5);
                    int b = (int)(lit.B + (faded.B - lit.B) * t + 0.5);
                    int aCol = (int)((lit.A + (faded.A - lit.A) * t) * edgeA + 0.5);
                    if (aCol <= 0)
                    {
                        for (int y = 0; y < h; y++) *(uint*)(basePtr + y * stride + dstOff) = 0;
                        continue;
                    }
                    for (int y = 0; y < h; y++)
                    {
                        int c = cov[y * w + x];
                        byte* p = basePtr + y * stride + dstOff;
                        if (c == 0) { *(uint*)p = 0; continue; }
                        int a = (c * aCol + 127) / 255;
                        p[0] = (byte)((b * a + 127) / 255);
                        p[1] = (byte)((g * a + 127) / 255);
                        p[2] = (byte)((r * a + 127) / 255);
                        p[3] = (byte)a;
                    }
                }
                bmp.AddDirtyRect(new Int32Rect(rx0, 0, rx1 - rx0, h));
            }
            if (hasA) PaintRange(ax0, ax1);
            if (hasB) PaintRange(bx0, bx1);
        }
        finally { bmp.Unlock(); }
        if (_karaokeOnLayer && ReferenceEquals(bmp, _karaokeBmp))
        {
            if (hasA) CopyKaraoke(ax0, ax1);
            if (hasB) CopyKaraoke(bx0, bx1);
        }
    }
    // Whether the part behind the edge is drawn in a brush of its own rather than the sweep's: the line must then be drawn
    // again whenever the edge reaches another character.
    private bool LitByInk => _ink is not null || Foreground is not SolidColorBrush;
    // origin: where the line starts in the drawing, which the sweep's gradient is placed by.
    private void ApplyKaraoke(FormattedText text, double origin)
    {
        int total = Text.Length;
        if (total <= 0) return;
        if (_words is not { Count: > 0 })
        {
            // The words went away (another line, or a preview that has none): the line takes its own color back, as the draw
            // before it left the fades of its sweep on the text the cache holds.
            _drawnFirst = -1; _drawnRow = -1;
            if (!_faded) return;
            GlyphPaint.Invalidate(text);
            text.SetForegroundBrush(_ink ?? Foreground, 0, total); _faded = false;
            return;
        }
        _faded = true;
        GlyphPaint.Invalidate(text);
        text.SetForegroundBrush(_ink ?? Foreground, 0, total);
        if (Wrap)
        {
            // Wrapped rows each run left-to-right independently. Assign Foreground to rows already sung, mutable SweepBrush
            // (driven by _sweepShift) to the active row, and KaraokeFaded to rows ahead. MoveSweep() then only translates
            // _sweepShift.X while sweeping across a row and invalidates only when crossing to the next row (0..2 times/line).
            var wrapEdges = Edges(text);
            var rows = _wrapRows!;
            var (r, wrapFrom) = WrapSweepAt(wrapEdges, _charRights!, rows);
            var row = rows[r];
            if (row.End > row.Start) text.SetForegroundBrush(SweepBrush, row.Start, row.End - row.Start);
            if (row.End < total) text.SetForegroundBrush(KaraokeFaded, row.End, total - row.End);
            _drawnOrigin = origin; _drawnFirst = row.Start; _drawnRow = r; _drawnScale = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            PlaceSweep(wrapFrom);
            return;
        }
        // How far the line is drawn sung: the characters the sweep has passed keep the line's color, those ahead of it are
        // faded, so the line is legible in full while each lights up as it is sung. The base is re-applied first: the text held
        // back by the cache still carries the brushes of the draw before this one.
        var (first, from) = SweepAt(Edges(text));
        // With one brush for the whole line, the sweep's brush lights the part behind the edge too, so it covers the line from
        // its start and the line is never drawn again while the sweep crosses it. The ink brush of a fading surface (or a
        // foreground of more than one color) lights the characters before the edge instead.
        if (!LitByInk) first = 0;
        if (first < total) text.SetForegroundBrush(SweepBrush, first, total - first);
        _drawnOrigin = origin; _drawnFirst = first; _drawnRow = -1; _drawnScale = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        PlaceSweep(from);
    }
    // The colors ApplyKaraoke gave the line, for the collapsed row, which lays the line out in pieces of its own (CompactText):
    // the characters before the first the sweep's edge touches in the line's own color, the rest in the sweep's brush. None
    // without words.
    private List<(int Start, int Length, Brush Brush)>? KaraokeRuns()
    {
        if (!_faded || _drawnFirst < 0) return null;
        int total = Text.Length;
        var runs = new List<(int, int, Brush)>(2);
        if (_drawnFirst > 0) runs.Add((0, Math.Min(_drawnFirst, total), _ink ?? Foreground));
        if (_drawnFirst < total) runs.Add((_drawnFirst, total - _drawnFirst, SweepBrush));
        return runs;
    }
    // The left edge of each character of Text in the laid-out line (and the line's end last), from the start of the line. A
    // surrogate pair's halves split its width, as the sweep counts them as two characters. For wrapped lines, also records
    // per-character right edges and visual row spans once per layout so MoveSweep needs no per-frame InvalidateVisual.
    private double[] Edges(FormattedText text)
    {
        if (_edges is { } known && known.Length == Text.Length + 1 && (!Wrap || _wrapRows is not null)) return known;
        int total = Text.Length;
        var edges = new double[total + 1];
        var rights = Wrap ? new double[total] : null;
        var rows = Wrap ? new List<(int Start, int End, double MinLeft, double MaxRight)>(Math.Max(1, WrapLines)) : null;
        double right = 0, rowTop = double.NaN, rowMin = double.PositiveInfinity, rowMax = double.NegativeInfinity;
        int rowStart = 0;
        double rowStep = Math.Max(2, FontSize * .4);
        for (int i = 0; i < total;)
        {
            int length = i + 1 < total && char.IsHighSurrogate(Text[i]) && char.IsLowSurrogate(Text[i + 1]) ? 2 : 1;
            var bounds = text.BuildHighlightGeometry(new Point(0, 0), i, length)?.Bounds ?? Rect.Empty;
            if (Wrap)
            {
                if (!bounds.IsEmpty)
                {
                    if (!double.IsNaN(rowTop) && bounds.Top > rowTop + rowStep)
                    {
                        rows!.Add((rowStart, i, double.IsFinite(rowMin) ? rowMin : 0, double.IsFinite(rowMax) ? rowMax : 0));
                        rowStart = i; rowTop = bounds.Top; rowMin = bounds.Left; rowMax = bounds.Right;
                    }
                    else
                    {
                        if (double.IsNaN(rowTop)) rowTop = bounds.Top;
                        rowMin = Math.Min(rowMin, bounds.Left);
                        rowMax = Math.Max(rowMax, bounds.Right);
                    }
                    double left = bounds.Left, charRight = Math.Max(left, bounds.Right);
                    edges[i] = left; rights![i] = charRight; right = charRight;
                    if (length == 2) { edges[i + 1] = (left + charRight) / 2; rights[i + 1] = charRight; }
                }
                else
                {
                    double fallback = double.IsFinite(rowMax) ? rowMax : right;
                    edges[i] = fallback; rights![i] = fallback;
                    if (length == 2) { edges[i + 1] = fallback; rights[i + 1] = fallback; }
                }
            }
            else
            {
                double left = bounds.IsEmpty ? right : bounds.Left;
                right = bounds.IsEmpty ? left : Math.Max(left, bounds.Right);
                edges[i] = left;
                if (length == 2) edges[i + 1] = (left + right) / 2;
            }
            i += length;
        }
        edges[total] = right;
        if (Wrap)
        {
            rows!.Add((rowStart, total, double.IsFinite(rowMin) ? rowMin : 0, double.IsFinite(rowMax) ? rowMax : right));
            _charRights = rights;
            _wrapRows = [.. rows];
        }
        return _edges = edges;
    }
    // The line's own color, which the lit part is drawn in: the ink brush's where it fades at the ends (InkFade), the
    // foreground's otherwise.
    private Color InkColor => (_ink as SolidColorBrush)?.Color ?? (Foreground as SolidColorBrush)?.Color ?? Colors.White;
    // The sweep's edge, one SoftEdge wide from where _sweepShift puts it: the line's color before it, the faded color after it.
    // It is left unfrozen, so moving it reaches the drawing that holds it; made again for another color, faded color or font size.
    private Brush SweepBrush
    {
        get
        {
            Color color = InkColor, faded = FadedColor(color);
            double soft = SweepSoft;
            if (_sweepBrush is not null && _sweepColor == color && _sweepFaded == faded && _sweepSoft == soft) return _sweepBrush;
            _sweepBrush = new LinearGradientBrush(new GradientStopCollection { new(color, 0), new(faded, 1) },
                new Point(0, 0), new Point(soft, 0)) { MappingMode = BrushMappingMode.Absolute, Transform = _sweepShift };
            _sweepColor = color; _sweepFaded = faded; _sweepSoft = soft;
            return _sweepBrush;
        }
    }
    private SolidColorBrush? _karaokeFaded;
    private Color? _karaokeColor;
    private Brush KaraokeFaded
    {
        get
        {
            Color color = FadedColor(InkColor);
            if (_karaokeColor == color && _karaokeFaded is not null) return _karaokeFaded;
            var faded = new SolidColorBrush(color); faded.Freeze();
            _karaokeFaded = faded; _karaokeColor = color;
            return faded;
        }
    }
    // The color the words still to come are drawn in (KaraokeColors.Faded).
    private Color FadedColor(Color color)
    {
        var faded = KaraokeColors.Faded(new ThemeColor(color.A, color.R, color.G, color.B), Look.HighContrast, Look.Current["textTertiary"]);
        return Color.FromArgb(faded.A, faded.R, faded.G, faded.B);
    }
    private FormattedText Formatted
    {
        get
        {
            // Laid out in the font of its day: another font sets it again.
            if (_formattedFont != Fonts.Version) { _formatted = null; _formattedFont = Fonts.Version; }
            return _formatted ??= Format();
        }
    }
    private int _formattedFont = -1;
    private FormattedText Format()
    {
        _edges = null; _charRights = null; _wrapRows = null; _drawnRow = -1;
        var text = new FormattedText(Text + Tail, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            _typeface, FontSize, _ink ?? Foreground, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        if (Wrap)
        {
            double width = _drawWidth > 0 ? _drawWidth : ActualWidth > 0 ? ActualWidth : RenderSize.Width;
            if (width > 0) WrapAt(text, width);
            else { text.MaxLineCount = Math.Max(1, WrapLines); text.Trimming = TextTrimming.WordEllipsis; }
            _wrapWidth = width > 0 ? width : -1;
            text.TextAlignment = CenterWhenFits ? TextAlignment.Center : TextAlignment.Left;
        }
        if (Tail.Length > 0)
        {
            text.SetFontWeight(FontWeights.Normal, Text.Length, Tail.Length);
            if (TailFontSize > 0) text.SetFontSize(TailFontSize, Text.Length, Tail.Length);
            if (_ink is not null && _tailInk is not null) text.SetForegroundBrush(_tailInk, Text.Length, Tail.Length);
            else if (_ink is null && TailForeground is not null) text.SetForegroundBrush(TailForeground, Text.Length, Tail.Length);
        }
        return text;
    }
    public void SetScrolling(bool enabled) { _scrolling = Wrap ? false : enabled; UpdateAnimation(); }
    private void ResetText() { _formatted = null; _compactWidth = -1; _edges = null; _charRights = null; _wrapRows = null; _faded = false; _drawnFirst = -1; _drawnRow = -1; _sweepReady = false; _rested = false; _karaokeMask = null; _karaokePaintedX = double.NaN; _karaokeShiftX = double.NaN; ResetAnimation(); Painter.InvalidateVisual(); }
    // Scrolls the laps again from the start (the panel closed and the row shows again).
    public void Replay()
    {
        if (!_rested) return;
        _rested = false; ResetAnimation(); UpdateAnimation();
    }
    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    { base.OnDpiChanged(oldDpi, newDpi); _karaokeBmp = null; ResetText(); }
    private double EdgeStop => _fadeWidth > 0 ? Math.Min(.5, EdgeWidth / _fadeWidth) : 0;
    private void ResetAnimation()
    {
        _turn?.Stop(); StopGlide();
        _scroll = null; _running = false; _since = double.NaN; _elapsed = 0;
        SetScroll(0, 0, 0, 1 - EdgeStop);
        if (_karaokeMask is { } mask) PaintKaraokeScrollEdges(mask);
        if (_karaokeOnLayer && _layerStale) LayerAll();
    }
    private void UpdateAnimation()
    {
        bool running = _scrolling && ScrollAllowed && IsLoaded && IsVisible && !_hovered && !_rested && _overflow > 0 && (_formatted is not null || _compactWidth >= 0);
        // Rest, glide to the end, rest, start again (MarqueeCycle).
        if (_scroll is null && running) { _scroll = new MarqueeCycle(_overflow, Speed, EdgeWidth, EdgeStop); _elapsed = 0; }
        if (_scroll is not null && _running != running)
        {
            // Held, the text stays where the cycle stood, with no clock or timer left behind.
            double now = Eased.Now;
            if (running) _since = now;
            else { _elapsed = At(now); _since = double.NaN; }
            _running = running;
            Turn();
        }
        // Scrolling text takes the animated quality, which follows fractional offsets smoothly; otherwise WPF chooses, so resting
        // text gets the static quality and the island's scaling still counts as motion. The mode is a composition flag and does not
        // draw the text again.
        TextOptions.SetTextHintingMode(Painter, _running ? TextHintingMode.Animated : TextHintingMode.Auto);
    }

    // How long the cycle has run at a time, in seconds from its first start (not wrapped).
    private double At(double now) => _scroll is null ? 0 : double.IsNaN(_since) ? _elapsed : _elapsed + now - _since;

    // Shows where the cycle stands and, while it runs, waits for its next turn: a rest shows its still values with nothing
    // running, and a glide moves on the row clock (Glide) until the turn at its end.
    private void Turn()
    {
        if (_scroll is not { } cycle) { _turn?.Stop(); StopGlide(); return; }
        double now = Eased.Now, played = At(now), at = cycle.Wrap(played);
        _elapsed = played; if (_running) _since = now;
        _turn ??= new PromptTimer(Dispatcher, Turn);
        // Its laps done, the text rests at its start with no timer left.
        int laps = RowFrames.Plan.ScrollLaps;
        bool done = Laps && _running && cycle.Done(played, laps);
        if (done) at = cycle.Played(played, laps);
        Place(cycle, at);
        if (done)
        {
            _rested = true; _running = false; _since = double.NaN; _elapsed = 0; _turn.Stop(); StopGlide();
            TextOptions.SetTextHintingMode(Painter, TextHintingMode.Auto);
            Finished?.Invoke();
            return;
        }
        if (!_running) { _turn.Stop(); StopGlide(); return; }
        var stretch = cycle.StretchAt(at);
        if (stretch.Moving) StartGlide(); else StopGlide();
        // A hair past the turn; a timer that still lands short of it only waits out what is left.
        _turn.Interval = TimeSpan.FromSeconds(Math.Max(0, stretch.End - at) + .005);
        _turn.Start();
    }

    private void Place(MarqueeCycle cycle, double at)
    {
        SetScroll(cycle.Shift(at), cycle.Unshift(at), cycle.Left(at), cycle.Right(at));
        if (_karaokeMask is { } mask) PaintKaraokeScrollEdges(mask);
        if (_karaokeOnLayer && _layerStale) LayerAll();
    }

    private void StartGlide()
    {
        if (_gliding) return;
        _gliding = true;
        RowFrames.Start(this, Glide, static plan => plan.GlideFrames);
    }
    private void StopGlide()
    {
        if (!_gliding) return;
        _gliding = false;
        RowFrames.Stop(this);
    }
    // A frame of the glide. The turn at the glide's end places its last values and stops it; a frame that comes before that turn
    // and is already past the end shows the rest's values, which are the same.
    private bool Glide(double now)
    {
        if (!_gliding || !_running || _scroll is not { } cycle) { _gliding = false; return false; }
        Place(cycle, cycle.Wrap(At(now)));
        return true;
    }
    protected override void OnRender(DrawingContext dc) { if (_glyphs is null) Render(dc, RenderSize); }
    // The open page's current line (PanelLayer): while the panel stands still the line's picture is drawn by the window's layer
    // (LayerPicture), and each frame of the sweep draws there what Draw recorded, with the sweep's brush where it now stands;
    // the window composes no frame for it. The line is recorded each time it is drawn (a new row, a change of size or color),
    // as Draw does more than draw: it lays the sweep's brushes on the text.
    public bool PanelLayer { get; init; }
    private LayerPicture? _linePicture;
    private bool _layerPaused;
    // The line moves with no layout (a line change slides and fades it): WPF draws it until it rests again.
    internal bool LayerPaused
    {
        get => _layerPaused;
        set
        {
            if (_layerPaused == value) return;
            _layerPaused = value;
            if (value) _linePicture?.Off();
            else if (PanelLayer && _lineDrawing is not null) LinePicture.Show();
        }
    }
    private DrawingGroup? _lineDrawing;
    private LayerPicture LinePicture => _linePicture ??= new LayerPicture(Painter, dc => { if (_lineDrawing is { } drawing) dc.DrawDrawing(drawing); });
    private void Render(DrawingContext dc, Size size)
    {
        if (!PanelLayer) { Draw(dc, size); return; }
        _lineDrawing ??= new DrawingGroup();
        using (var recorded = _lineDrawing.Open()) Draw(recorded, size);
        if (!_layerPaused && LinePicture.Show(render: true) && LinePicture.HidesHost) dc.DrawRectangle(Brushes.Transparent, null, new Rect(size));
        else dc.DrawDrawing(_lineDrawing);
    }
    // The size comes from the element that draws: the child renders during this element's arrange, before its own size is set.
    private void Draw(DrawingContext dc, Size size)
    {
        if (size.Width <= 0) return;
        _drawWidth = size.Width;
        double scale = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        double Snap(double value) => Math.Round(value * scale) / scale;
        bool compactSingle = IsCompactSingleLine;
        FormattedText? text = null;
        double measuredWidth;
        if (compactSingle)
        {
            if (_formattedFont != Fonts.Version) { _compactWidth = -1; _edges = null; _karaokeMask = null; _formattedFont = Fonts.Version; }
            measuredWidth = _compactWidth >= 0 ? _compactWidth : (_compactWidth = CompactText.Width(Text, _typeface, FontSize, scale));
        }
        else
        {
            if (Wrap && (_formatted is null || Math.Abs(_wrapWidth - size.Width) > .5))
                _formatted = null;
            text = Formatted;
            measuredWidth = text.Width;
        }
        // Whole device pixels for the scroll distance, the centred start and the baseline, so resting glyphs are not split across
        // pixels at 150 %. The small allowance keeps rounding noise from starting a one-pixel scroll. Wrapped lyrics do not scroll.
        double overflow = Wrap ? 0 : MusicTitleFit.Overflow(measuredWidth, size.Width, scale);
        double fadeWidth = overflow > 0 ? size.Width : 0;
        if (_fadeWidth != fadeWidth)
        {
            _fadeWidth = fadeWidth;
            _karaokePaintedX = double.NaN;
            _karaokeShiftX = double.NaN;
            if (_inkFade)
            {
                // The text's own brush fades at the ends (see InkFade).
                var ink = (Foreground as SolidColorBrush)?.Color ?? Colors.White;
                _left.Color = _right.Color = ink;
                var clear = Color.FromArgb(0, ink.R, ink.G, ink.B);
                _ink = fadeWidth > 0 ? new LinearGradientBrush(new GradientStopCollection { new(clear, 0), _left, _right, new(clear, 1) },
                    new Point(0, 0), new Point(fadeWidth, 0)) { MappingMode = BrushMappingMode.Absolute, Transform = _unshift } : null;
                // The tail fades in its own color (TailForeground, as it is drawn when the line fits); its stops take the same offsets.
                var tailColor = (TailForeground as SolidColorBrush)?.Color ?? ink;
                _tailLeft.Color = _tailRight.Color = tailColor;
                var tailClear = Color.FromArgb(0, tailColor.R, tailColor.G, tailColor.B);
                _tailInk = fadeWidth > 0 && Tail.Length > 0 ? new LinearGradientBrush(new GradientStopCollection { new(tailClear, 0), _tailLeft, _tailRight, new(tailClear, 1) },
                    new Point(0, 0), new Point(fadeWidth, 0)) { MappingMode = BrushMappingMode.Absolute, Transform = _unshift } : null;
                if (!compactSingle) { _formatted = null; text = Formatted; }
            }
            else
            {
                // Coordinates from this element's own width, like MusicVisuals.Fade.
                var edge = _backdrop ?? Colors.Transparent;
                var fade = fadeWidth > 0 ? new LinearGradientBrush(new GradientStopCollection { new(edge, 0), _left, _right, new(edge, 1) },
                    new Point(0, 0), new Point(fadeWidth, 0)) { MappingMode = BrushMappingMode.Absolute } : null;
                if (_glyphs is null) OpacityMask = fade; else _fade = fade;
            }
        }
        if (_overflow != overflow) { _overflow = overflow; ResetAnimation(); }
        // Cover the whole box, as the carousel's background does, so the mask layer's edge is not the text's edge.
        if (overflow > 0) dc.DrawRectangle(Brushes.Transparent, null, new Rect(size));
        if (_glyphs is null)
        {
            if (_clipRect is null || _clipSize != size) { _clipSize = size; _clipRect = new RectangleGeometry(new Rect(size)); _clipRect.Freeze(); }
            dc.PushClip(_clipRect);
        }
        dc.PushTransform(_shift);
        double x = Wrap || overflow > 0 || !CenterWhenFits ? 0 : Snap((size.Width - measuredWidth) / 2);
        if (compactSingle)
        {
            double middle = Middle!.Value;
            if (_words is { Count: > 0 } && Text.Length > 0)
            {
                _faded = true;
                var edges = _edges is { } known && known.Length == Text.Length + 1 ? known : (_edges = CompactText.CharEdges(Text, _typeface, FontSize, scale));
                var (first, from) = SweepAt(edges);
                bool useBmp = CanUseKaraokeBitmap;
                if (!LitByInk || useBmp) first = 0;
                _drawnOrigin = x; _drawnFirst = first; _drawnRow = -1; _drawnScale = scale;
                if (useBmp)
                {
                    var lit = InkColor;
                    byte lum = (byte)((lit.R * 54 + lit.G * 183 + lit.B * 19) >> 8);
                    if (_karaokeMask is not { } mask || Math.Abs(mask.ScaleX - scale) > 1e-4)
                    {
                        _karaokeMask = CompactText.BuildKaraokeMask(this, Text, _typeface, FontSize, x, middle, scale, lum);
                        _karaokePaintedX = double.NaN;
                    }
                    if (_karaokeMask is { } ready)
                    {
                        if (_karaokeBmp is null || _karaokeBmp.PixelWidth != ready.Width || _karaokeBmp.PixelHeight != ready.Height)
                            _karaokeBmp = new WriteableBitmap(ready.Width, ready.Height, 96 * ready.ScaleX, 96 * ready.ScaleY, PixelFormats.Pbgra32, null);
                        double sweepDipX = Math.Round((_drawnOrigin + from) * _drawnScale) / _drawnScale;
                        PaintKaraokeBand(ready, sweepDipX, full: double.IsNaN(_karaokePaintedX));
                        if (!KaraokeOnLayer(ready, redraw: false)) dc.DrawImage(_karaokeBmp, ready.Destination);
                        else if (_baseBmp is { } shown) dc.DrawImage(shown, ready.Destination);
                    }
                    else KaraokeOffLayer();
                }
                else
                {
                    KaraokeOffLayer();
                    _karaokeMask = null;
                    PlaceSweep(from);
                    CompactText.Draw(dc, this, Text, _typeface, FontSize, _ink ?? Foreground, x, middle, scale, KaraokeRuns());
                }
            }
            else
            {
                KaraokeOffLayer();
                _faded = false; _drawnFirst = -1; _drawnRow = -1; _karaokeMask = null; _karaokePaintedX = double.NaN;
                CompactText.Draw(dc, this, Text, _typeface, FontSize, _ink ?? Foreground, x, middle, scale, null);
            }
        }
        else
        {
            ApplyKaraoke(text!, x);
            double y = Wrap ? Snap(Math.Max(0, (size.Height - text!.Height) / 2)) : Snap((size.Height - text!.Height) / 2 + text.Baseline) - text.Baseline;
            GlyphPaint.Draw(dc, text, new Point(x, y), this);
        }
        dc.Pop();
        if (_glyphs is null) dc.Pop(); else if (_fade is not null) dc.DrawRectangle(_fade, null, new Rect(size));
        UpdateAnimation();
    }
}


