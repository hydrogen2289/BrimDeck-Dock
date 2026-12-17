using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using BrimDeck.Core;

namespace BrimDeck;

// Theme-aware color palette for the dot-matrix weather style across all built-in, custom, and High Contrast themes.
// Sky layout/glyph design adapted from jiuyang5354/bilibili-margin (MIT) and 21st "Weather Widget" (vijayksingh, MIT);
// palette derivation is BrimDeck's own (WeatherDotThemeColors); see ThirdPartyNotices.txt.
internal sealed class WeatherDotPalette
{
    private static readonly int LayerCount = Enum.GetValues<WeatherDotLayer>().Length;
    private static readonly ConditionalWeakTable<PanelLook, Cached> Cache = new();
    // The collapsed badge and the open page can be set to different transparencies and ask for their palettes in turn, so a few
    // are kept for each look (by whole percent); a new theme or High Contrast starts them over.
    private sealed class Cached
    {
        public bool Ready;
        public int Generation;
        public bool HighContrast;
        public int Next;
        public readonly int[] Buckets = new int[4];
        public readonly WeatherDotPalette?[] Values = new WeatherDotPalette?[4];
    }

    internal static WeatherDotPalette For(PanelLook look, double surfaceOpacity)
    {
        double clamped = look.HighContrast ? 1.0 : (double.IsFinite(surfaceOpacity) ? Math.Clamp(surfaceOpacity, 0.0, 1.0) : 1.0);
        int bucket = (int)Math.Round(clamped * 100);
        var entry = Cache.GetOrCreateValue(look);
        if (!entry.Ready || entry.Generation != look.Generation || entry.HighContrast != look.HighContrast)
        {
            Array.Clear(entry.Values);
            entry.Next = 0;
            entry.Generation = look.Generation;
            entry.HighContrast = look.HighContrast;
            entry.Ready = true;
        }
        for (int i = 0; i < entry.Values.Length; i++)
            if (entry.Values[i] is { } kept && entry.Buckets[i] == bucket) return kept;
        var made = new WeatherDotPalette(look, bucket / 100.0);
        entry.Buckets[entry.Next] = bucket;
        entry.Values[entry.Next] = made;
        entry.Next = (entry.Next + 1) % entry.Values.Length;
        return made;
    }
    private readonly double _surfaceOpacity;
    internal bool IsLight { get; }
    internal bool IsPixel { get; }
    internal bool IsGlass { get; }
    internal bool HighContrast { get; }
    internal bool OpaqueWell => !IsGlass && !HighContrast && _surfaceOpacity >= 0.995;
    internal int FrameMs { get; }
    internal Brush WellBg { get; }
    internal Brush WellBorder { get; }
    internal Brush Divider { get; }
    internal Brush TimeInk { get; }
    internal Brush Primary { get; }
    internal Brush Secondary { get; }
    internal Brush Tertiary { get; }
    internal Brush LiveLed { get; }
    internal Brush LiveHalo { get; }
    internal Brush StaleLed { get; }
    internal Brush StaleHalo { get; }
    internal Brush BarOff { get; }
    internal Brush BarNow { get; }
    internal Brush BarSun { get; }
    internal Brush BarCloud { get; }
    internal Brush BarRain { get; }
    internal Brush BarSnow { get; }
    internal Brush BarDust { get; }

    private readonly Brush[] _layers;
    private readonly Brush[] _skyLayers;
    private readonly Brush[] _glyphLayers;
    private readonly Brush[] _warnBg;
    private readonly Brush[] _warnBorder;
    private readonly Brush[] _warnInk;

    private WeatherDotPalette(PanelLook look, double surfaceOpacity)
    {
        _surfaceOpacity = look.HighContrast ? 1.0 : (double.IsFinite(surfaceOpacity) ? Math.Clamp(surfaceOpacity, 0.0, 1.0) : 1.0);
        var palette = look.Current;
        var effects = palette.Effects;
        IsPixel = effects.Pixel > 0;
        IsGlass = palette["surface"].A < 255 || effects.SurfaceGradient is { Count: > 1 };
        HighContrast = look.HighContrast;

        double pace = palette.Motion.Pace is > 0.4 and <= 2.5 ? palette.Motion.Pace : 1.0;
        FrameMs = Math.Clamp((int)Math.Round(WeatherDotSky.FrameMs * pace), 110, 320);

        Primary = UI.Brush(look.Primary);
        Tertiary = UI.Brush(look.Tertiary);

        var c = WeatherDotThemeColors.From(palette, _surfaceOpacity);
        IsLight = c.IsLight;
        Secondary = HighContrast ? UI.Brush(look.Secondary) : Freeze(c.SecondaryInk);
        Divider = HighContrast ? UI.Brush(look.Hairline) : Freeze(c.Divider);
        TimeInk = HighContrast ? Secondary : Freeze(c.TimeInk);

        _layers = new Brush[LayerCount];
        _warnBg = new Brush[4];
        _warnBorder = new Brush[4];
        _warnInk = new Brush[4];
        if (HighContrast)
        {
            _skyLayers = _layers;
            _glyphLayers = _layers;
            WellBg = Freeze(SystemColors.WindowColor);
            WellBorder = Freeze(SystemColors.WindowTextColor);

            Color hcText = SystemColors.WindowTextColor;
            Color hcHighlight = SystemColors.HighlightColor;
            Color hcGray = SystemColors.GrayTextColor;

            _layers[(int)WeatherDotLayer.Off] = Freeze(WithAlpha(hcGray, 56));
            _layers[(int)WeatherDotLayer.Glow] = Freeze(WithAlpha(hcHighlight, 90));
            _layers[(int)WeatherDotLayer.Star] = Freeze(hcText);
            _layers[(int)WeatherDotLayer.MoonDark] = Freeze(WithAlpha(hcText, 58));
            _layers[(int)WeatherDotLayer.Moon] = Freeze(hcText);
            _layers[(int)WeatherDotLayer.Sun] = Freeze(hcHighlight);
            _layers[(int)WeatherDotLayer.Ray] = Freeze(hcHighlight);
            _layers[(int)WeatherDotLayer.Heat] = Freeze(WithAlpha(hcHighlight, 104));
            _layers[(int)WeatherDotLayer.Bird] = Freeze(hcGray);
            _layers[(int)WeatherDotLayer.Snow] = Freeze(hcText);
            _layers[(int)WeatherDotLayer.Rain] = Freeze(hcHighlight);
            _layers[(int)WeatherDotLayer.Bolt] = Freeze(hcHighlight);
            _layers[(int)WeatherDotLayer.Cloud] = Freeze(hcText);
            _layers[(int)WeatherDotLayer.CloudDark] = Freeze(hcGray);
            _layers[(int)WeatherDotLayer.Fog] = Freeze(WithAlpha(hcText, 140));
            _layers[(int)WeatherDotLayer.Wind] = Freeze(hcGray);
            _layers[(int)WeatherDotLayer.Hill] = Freeze(hcGray);
            _layers[(int)WeatherDotLayer.Horizon] = Freeze(hcText);
            _layers[(int)WeatherDotLayer.Dust] = Freeze(hcHighlight);
            _layers[(int)WeatherDotLayer.Water] = Freeze(WithAlpha(hcHighlight, 185));
            _layers[(int)WeatherDotLayer.AccentLit] = Freeze(hcHighlight);

            BarOff = Freeze(WithAlpha(hcGray, 72));
            BarNow = Primary;
            BarSun = Freeze(hcHighlight);
            BarCloud = Freeze(hcGray);
            BarRain = Freeze(hcHighlight);
            BarSnow = Freeze(hcText);
            BarDust = Freeze(hcHighlight);

            LiveLed = Freeze(hcHighlight);
            LiveHalo = Freeze(WithAlpha(hcHighlight, 56));
            StaleLed = Freeze(hcGray);
            StaleHalo = Freeze(WithAlpha(hcGray, 56));

            var hcBg = Freeze(SystemColors.WindowColor);
            var hcBorder = Freeze(hcHighlight);
            var hcInk = Freeze(hcText);
            for (int i = 0; i < 4; i++) { _warnBg[i] = hcBg; _warnBorder[i] = hcBorder; _warnInk[i] = hcInk; }
        }
        else
        {
            WellBg = Freeze(c.WellBg);
            WellBorder = Freeze(c.WellBorder);

            _layers[(int)WeatherDotLayer.Off] = Freeze(c.Off);
            _layers[(int)WeatherDotLayer.Glow] = Freeze(c.Glow);
            _layers[(int)WeatherDotLayer.Star] = Freeze(c.Star);
            _layers[(int)WeatherDotLayer.MoonDark] = Freeze(c.MoonDark);
            _layers[(int)WeatherDotLayer.Moon] = Freeze(c.Moon);
            _layers[(int)WeatherDotLayer.Sun] = Freeze(c.Sun);
            _layers[(int)WeatherDotLayer.Ray] = Freeze(c.Ray);
            _layers[(int)WeatherDotLayer.Heat] = Freeze(c.Heat);
            _layers[(int)WeatherDotLayer.Bird] = Freeze(c.Bird);
            _layers[(int)WeatherDotLayer.Snow] = Freeze(c.Snow);
            _layers[(int)WeatherDotLayer.Rain] = Freeze(c.Rain);
            _layers[(int)WeatherDotLayer.Bolt] = Freeze(c.Bolt);
            _layers[(int)WeatherDotLayer.Cloud] = Freeze(c.Cloud);
            _layers[(int)WeatherDotLayer.CloudDark] = Freeze(c.CloudDark);
            _layers[(int)WeatherDotLayer.Fog] = Freeze(c.Fog);
            _layers[(int)WeatherDotLayer.Wind] = Freeze(c.Wind);
            _layers[(int)WeatherDotLayer.Hill] = Freeze(c.Hill);
            _layers[(int)WeatherDotLayer.Horizon] = Freeze(c.Horizon);
            _layers[(int)WeatherDotLayer.Dust] = Freeze(c.Dust);
            _layers[(int)WeatherDotLayer.Water] = Freeze(c.Water);
            _layers[(int)WeatherDotLayer.AccentLit] = Freeze(c.AccentLit);

            // On opaque wells, pre-composite semi-transparent sky layers onto WellRef so drawing over the
            // static full Off background grid has zero double-alpha darkening or brightening.
            if (OpaqueWell)
            {
                _skyLayers = (Brush[])_layers.Clone();
                _skyLayers[(int)WeatherDotLayer.Glow] = Freeze(c.Glow.Over(c.WellRef));
                _skyLayers[(int)WeatherDotLayer.MoonDark] = Freeze(c.MoonDark.Over(c.WellRef));
                _skyLayers[(int)WeatherDotLayer.Heat] = Freeze(c.Heat.Over(c.WellRef));
                _skyLayers[(int)WeatherDotLayer.Fog] = Freeze(c.Fog.Over(c.WellRef));
            }
            else
            {
                _skyLayers = _layers;
            }

            var g = c.Glyphs;
            _glyphLayers = new Brush[LayerCount];
            _glyphLayers[(int)WeatherDotLayer.Off] = Freeze(g.Off);
            _glyphLayers[(int)WeatherDotLayer.Glow] = Freeze(g.Glow);
            _glyphLayers[(int)WeatherDotLayer.Star] = Freeze(g.Star);
            _glyphLayers[(int)WeatherDotLayer.MoonDark] = Freeze(g.MoonDark);
            _glyphLayers[(int)WeatherDotLayer.Moon] = Freeze(g.Moon);
            _glyphLayers[(int)WeatherDotLayer.Sun] = Freeze(g.Sun);
            _glyphLayers[(int)WeatherDotLayer.Ray] = Freeze(g.Ray);
            _glyphLayers[(int)WeatherDotLayer.Heat] = Freeze(g.Heat);
            _glyphLayers[(int)WeatherDotLayer.Bird] = Freeze(g.Bird);
            _glyphLayers[(int)WeatherDotLayer.Snow] = Freeze(g.Snow);
            _glyphLayers[(int)WeatherDotLayer.Rain] = Freeze(g.Rain);
            _glyphLayers[(int)WeatherDotLayer.Bolt] = Freeze(g.Bolt);
            _glyphLayers[(int)WeatherDotLayer.Cloud] = Freeze(g.Cloud);
            _glyphLayers[(int)WeatherDotLayer.CloudDark] = Freeze(g.CloudDark);
            _glyphLayers[(int)WeatherDotLayer.Fog] = Freeze(g.Fog);
            _glyphLayers[(int)WeatherDotLayer.Wind] = Freeze(g.Wind);
            _glyphLayers[(int)WeatherDotLayer.Hill] = Freeze(g.Hill);
            _glyphLayers[(int)WeatherDotLayer.Horizon] = Freeze(g.Horizon);
            _glyphLayers[(int)WeatherDotLayer.Dust] = Freeze(g.Dust);
            _glyphLayers[(int)WeatherDotLayer.Water] = Freeze(g.Water);
            _glyphLayers[(int)WeatherDotLayer.AccentLit] = Freeze(g.AccentLit);

            BarOff = Freeze(c.BarOff);
            BarNow = Freeze(c.BarNow);
            BarSun = Freeze(c.BarSun);
            BarCloud = Freeze(c.BarCloud);
            BarRain = Freeze(c.BarRain);
            BarSnow = Freeze(c.BarSnow);
            BarDust = Freeze(c.BarDust);

            LiveLed = Freeze(c.LiveLed);
            LiveHalo = Freeze(c.LiveHalo);
            StaleLed = Freeze(c.StaleLed);
            StaleHalo = Freeze(c.StaleHalo);

            _warnBg[(int)WarningTone.Blue] = Freeze(c.WarnBlueBg);
            _warnBorder[(int)WarningTone.Blue] = Freeze(c.WarnBlueBorder);
            _warnInk[(int)WarningTone.Blue] = Freeze(c.WarnBlueInk);
            _warnBg[(int)WarningTone.Yellow] = Freeze(c.WarnYellowBg);
            _warnBorder[(int)WarningTone.Yellow] = Freeze(c.WarnYellowBorder);
            _warnInk[(int)WarningTone.Yellow] = Freeze(c.WarnYellowInk);
            _warnBg[(int)WarningTone.Orange] = Freeze(c.WarnOrangeBg);
            _warnBorder[(int)WarningTone.Orange] = Freeze(c.WarnOrangeBorder);
            _warnInk[(int)WarningTone.Orange] = Freeze(c.WarnOrangeInk);
            _warnBg[(int)WarningTone.Red] = Freeze(c.WarnRedBg);
            _warnBorder[(int)WarningTone.Red] = Freeze(c.WarnRedBorder);
            _warnInk[(int)WarningTone.Red] = Freeze(c.WarnRedInk);
        }
    }

    internal Brush SkyLayer(WeatherDotLayer layer) => _skyLayers[(int)layer];
    internal Brush GlyphLayer(WeatherDotLayer layer) => _glyphLayers[(int)layer];
    internal Brush WarnBg(WarningTone tone) => _warnBg[(int)tone];
    internal Brush WarnBorder(WarningTone tone) => _warnBorder[(int)tone];
    internal Brush WarnInk(WarningTone tone) => _warnInk[(int)tone];

    internal Brush BarFill(WeatherPhenomenon p)
    {
        if (p.IsUnknown) return BarCloud;
        if (p.HasThunder || p.PrecipKind is WeatherPrecipKind.Rain or WeatherPrecipKind.Hail) return BarRain;
        if (p.PrecipKind is WeatherPrecipKind.Snow or WeatherPrecipKind.Sleet or WeatherPrecipKind.FreezingRain) return BarSnow;
        if (p.Obscuration == WeatherObscuration.Dust) return BarDust;
        if (p.Obscuration != WeatherObscuration.None || p.CloudCover >= 0.78 || p.WindLevel >= 0.70) return BarCloud;
        return BarSun;
    }

    private static Color WithAlpha(Color c, byte a) => Color.FromArgb(a, c.R, c.G, c.B);
    private static Brush Freeze(ThemeColor c) => Freeze(PanelTheme.ToColor(c));
    private static Brush Freeze(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
}

// Crisp pixel-block temperature digits (5x7 bitmap glyphs snapped to device pixels).
internal sealed class PixelTempElement : FrameworkElement
{
    private static readonly Dictionary<char, string[]> Glyphs = new()
    {
        ['0'] = ["01110", "10001", "10011", "10101", "11001", "10001", "01110"],
        ['1'] = ["00100", "01100", "00100", "00100", "00100", "00100", "01110"],
        ['2'] = ["01110", "10001", "00001", "00010", "00100", "01000", "11111"],
        ['3'] = ["11110", "00001", "00001", "01110", "00001", "00001", "11110"],
        ['4'] = ["00010", "00110", "01010", "10010", "11111", "00010", "00010"],
        ['5'] = ["11111", "10000", "11110", "00001", "00001", "10001", "01110"],
        ['6'] = ["01110", "10000", "11110", "10001", "10001", "10001", "01110"],
        ['7'] = ["11111", "00001", "00010", "00100", "01000", "01000", "01000"],
        ['8'] = ["01110", "10001", "10001", "01110", "10001", "10001", "01110"],
        ['9'] = ["01110", "10001", "10001", "01111", "00001", "00010", "01100"],
        ['-'] = ["0000", "0000", "0000", "1111", "0000", "0000", "0000"],
        ['—'] = ["0000", "0000", "0000", "1111", "0000", "0000", "0000"],
        ['°'] = ["0110", "1001", "1001", "0110", "0000", "0000", "0000"],
        ['C'] = ["01110", "10001", "10000", "10000", "10000", "10001", "01110"],
        ['F'] = ["11111", "10000", "10000", "11110", "10000", "10000", "10000"],
    };

    private string _text;
    private double _block;
    private Brush _brush;

    internal PixelTempElement(string text, double block, Brush brush)
    {
        _text = text;
        _block = Math.Max(1, block);
        _brush = brush;
        IsHitTestVisible = false;
        SnapsToDevicePixels = true;
    }

    internal void Update(string text, double block, Brush brush)
    {
        bool sizeChanged = _text != text || Math.Abs(_block - block) > 0.01;
        _text = text;
        _block = Math.Max(1, block);
        _brush = brush;
        if (sizeChanged) InvalidateMeasure();
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        int cols = 0;
        for (int i = 0; i < _text.Length; i++)
        {
            if (!Glyphs.TryGetValue(_text[i], out var rows)) continue;
            if (cols > 0) cols += 1;
            cols += rows[0].Length;
        }
        return new Size(Math.Max(0, cols * _block), 7 * _block);
    }

    protected override void OnRender(DrawingContext dc)
    {
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (dpi <= 0) dpi = 1;
        double step = Math.Max(1.0 / dpi, Math.Round(_block * dpi) / dpi);
        double Snap(double v) => Math.Round(v * dpi, MidpointRounding.AwayFromZero) / dpi;

        double totalWidth = 0;
        for (int i = 0; i < _text.Length; i++)
        {
            if (!Glyphs.TryGetValue(_text[i], out var rows)) continue;
            if (totalWidth > 0) totalWidth += step;
            totalWidth += rows[0].Length * step;
        }

        double x = Snap(Math.Max(0, (ActualWidth - totalWidth) / 2.0));
        double top = Snap(Math.Max(0, (ActualHeight - 7 * step) / 2.0));

        for (int i = 0; i < _text.Length; i++)
        {
            if (!Glyphs.TryGetValue(_text[i], out var rows)) continue;
            for (int r = 0; r < rows.Length; r++)
            {
                var row = rows[r];
                for (int c = 0; c < row.Length; c++)
                {
                    if (row[c] != '1') continue;
                    double left = Snap(x + c * step);
                    double right = Snap(x + (c + 1) * step);
                    double y = Snap(top + r * step);
                    double bottom = Snap(top + (r + 1) * step);
                    dc.DrawRectangle(_brush, null, new Rect(left, y, right - left, bottom - y));
                }
            }
            x += (rows[0].Length + 1) * step;
        }
    }
}

// 7x7 dot-matrix mini weather icon for hourly strip, daily rows, and compact notch/capsule badges.
internal sealed class WeatherDotGlyph : FrameworkElement
{
    private readonly WeatherPhenomenon _phenomenon;
    private readonly bool _day;
    private readonly WeatherDotPalette _palette;

    internal WeatherDotGlyph(WeatherPhenomenon phenomenon, bool day, WeatherDotPalette palette)
    {
        _phenomenon = phenomenon;
        _day = day;
        _palette = palette;
        IsHitTestVisible = false;
        SnapsToDevicePixels = true;
    }

    protected override void OnRender(DrawingContext dc)
    {
        double size = Math.Min(ActualWidth, ActualHeight);
        if (size <= 0) return;
        double pitch = size / 7.0;
        double dot = pitch * 0.78;
        double pad = (pitch - dot) / 2.0;
        double ox = (ActualWidth - size) / 2.0;
        double oy = (ActualHeight - size) / 2.0;
        var cells = WeatherDotSky.GlyphGrid(_phenomenon, _day);
        for (int y = 0; y < 7; y++)
            for (int x = 0; x < 7; x++)
            {
                var layer = cells[y * 7 + x];
                if (layer == WeatherDotLayer.Off) continue;
                dc.DrawRectangle(_palette.GlyphLayer(layer), null, new Rect(ox + x * pitch + pad, oy + y * pitch + pad, dot, dot));
            }
    }
}

// Discrete segmented horizontal temperature bar (unlit range, weather-colored daily range, current-temp marker).
internal sealed class WeatherDotRangeBar : FrameworkElement
{
    private readonly int _scaleLow;
    private readonly int _span;
    private readonly double _dayLow;
    private readonly double _dayHigh;
    private readonly double? _currentTemp;
    private readonly WeatherPhenomenon _phenomenon;
    private readonly WeatherDotPalette _palette;

    internal WeatherDotRangeBar(int scaleLow, int span, double dayLow, double dayHigh, double? currentTemp, WeatherPhenomenon phenomenon, WeatherDotPalette palette)
    {
        _scaleLow = scaleLow;
        _span = Math.Max(1, span);
        _dayLow = dayLow;
        _dayHigh = dayHigh;
        _currentTemp = currentTemp;
        _phenomenon = phenomenon;
        _palette = palette;
        IsHitTestVisible = false;
        SnapsToDevicePixels = true;
    }

    protected override void OnRender(DrawingContext dc)
    {
        double width = ActualWidth, height = ActualHeight;
        if (width <= 2 || height <= 0) return;
        var cells = WeatherDotSky.PlanRangeBar(_scaleLow, _span, _dayLow, _dayHigh, _currentTemp);
        int segments = cells.Count;
        double gap = segments > 12 ? 2.0 : 3.0;
        double segW = (width - gap * (segments - 1)) / segments;
        if (segW < 1.5)
        {
            gap = 1.0;
            segW = Math.Max(1.0, (width - gap * (segments - 1)) / segments);
        }
        double barH = Math.Min(height, 5.5);
        double y = (height - barH) / 2.0;

        var litBrush = _palette.BarFill(_phenomenon);

        for (int i = 0; i < segments; i++)
        {
            Brush fill = cells.NowIndex == i
                ? _palette.BarNow
                : i >= cells.LowIndex && i <= cells.HighIndex
                    ? litBrush
                    : _palette.BarOff;
            dc.DrawRectangle(fill, null, new Rect(i * (segW + gap), y, segW, barH));
        }
    }
}

// Animated dot-matrix sky canvas on its own timer of a few frames a second. It moves only while it can be seen: shown, the panel's
// animations on (Soft.At), the weather known, and the screen on and unlocked (DisplayPower.Unseen), as the other panel animations.
// Each tick works out the next frame and compares it with the one shown: an unchanged frame is not drawn again, and of a changed
// one only the layers whose dots moved get a new shape. On opaque wells the unlit grid is one shape built when the size changes,
// drawn under the lit layers; on glass and High Contrast wells the unlit dots are left out where a lit one stands.
internal sealed class WeatherDotSkyCanvas : FrameworkElement
{
    private static readonly int LayerCount = Enum.GetValues<WeatherDotLayer>().Length;

    private WeatherDotPalette _palette;
    private WeatherSceneParams _scene = new(WeatherPhenomenon.Resolve(2), 12.0, 6.0, 18.0, true, 0.5);
    private bool _paused;
    private bool _watchingSystem;
    private int _tick;
    private DispatcherTimer? _timer;
    // The frame shown and a spare one the next frame is worked out in; the grid they are laid on; each layer's dots as one shape.
    private WeatherDotLayer[]? _cells, _spare;
    private int _cols, _rows, _horizon;
    private double _pitch, _top, _dpi = 1.0;
    private double[] _colLeft = [], _colRight = [], _rowTop = [], _rowBottom = [];
    private int[] _bucketCells = [];
    private StreamGeometry? _fullOffShape;
    private readonly StreamGeometry?[] _shapes = new StreamGeometry?[LayerCount];

    internal WeatherDotSkyCanvas(WeatherDotPalette palette)
    {
        _palette = palette;
        IsHitTestVisible = false;
        SnapsToDevicePixels = true;
        IsVisibleChanged += (_, _) => SyncMotion();
        Loaded += (_, _) => { WatchSystem(true); SyncMotion(); };
        Unloaded += (_, _) => { WatchSystem(false); StopMotion(); };
    }

    internal void SetState(WeatherSceneParams scene, WeatherDotPalette palette)
    {
        bool newPalette = !ReferenceEquals(_palette, palette);
        bool wellModeChanged = _palette.OpaqueWell != palette.OpaqueWell;
        _scene = scene;
        _palette = palette;
        if (wellModeChanged) _cells = null;
        if (_timer is not null) _timer.Interval = TimeSpan.FromMilliseconds(_palette.FrameMs);
        SyncMotion();
        if (Advance() || newPalette) InvalidateVisual();
    }

    internal void SetPaused(bool paused)
    {
        if (_paused == paused) return;
        _paused = paused;
        SyncMotion();
    }

    internal void Stop()
    {
        WatchSystem(false);
        _paused = true;
        StopMotion();
        _cells = _spare = null;
        _fullOffShape = null;
        Array.Clear(_shapes);
    }

    private void WatchSystem(bool on)
    {
        if (_watchingSystem == on) return;
        _watchingSystem = on;
        if (on)
        {
            SystemParameters.StaticPropertyChanged += OnSystemParametersChanged;
            Native.DisplayPower.Changed += SyncMotion;
        }
        else
        {
            SystemParameters.StaticPropertyChanged -= OnSystemParametersChanged;
            Native.DisplayPower.Changed -= SyncMotion;
        }
    }

    private void OnSystemParametersChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SystemParameters.HighContrast))
            Dispatcher.BeginInvoke(SyncMotion);
    }

    private bool ShouldAnimate()
        => IsLoaded && IsVisible && !_paused && !_scene.Sky.IsUnknown && !Native.DisplayPower.Unseen && Soft.At(this);

    private void SyncMotion()
    {
        if (ShouldAnimate())
        {
            if (_timer is null)
            {
                _timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
                {
                    Interval = TimeSpan.FromMilliseconds(_palette.FrameMs)
                };
                _timer.Tick += OnTick;
            }
            if (!_timer.IsEnabled) _timer.Start();
        }
        else StopMotion();
    }

    private void StopMotion()
    {
        if (_timer is not null && _timer.IsEnabled) _timer.Stop();
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (!ShouldAnimate()) { StopMotion(); return; }
        _tick++;
        if (Advance()) InvalidateVisual();
    }

    // Lays the grid on the canvas's size: square cells across all panel aspect ratios, with ground rows below the horizon for the
    // labels at the bottom. Builds the static full-grid Off shape once when dimensions or DPI change.
    private bool Fit(double w, double h)
    {
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (dpi <= 0) dpi = 1.0;
        double targetPitch = w >= 280 ? 8.5 : 7.5;
        int cols = Math.Clamp((int)Math.Round(w / targetPitch), 20, 46);
        double pitch = w / cols;
        int rows = Math.Clamp((int)Math.Floor(h / pitch), 12, 32);
        int groundRows = Math.Clamp((int)Math.Ceiling(44.0 / pitch), 5, Math.Max(5, rows / 3));
        int horizon = Math.Clamp(rows - groundRows, 7, rows - 3);
        double top = Math.Max(0, (h - rows * pitch) / 2.0);
        if (cols == _cols && rows == _rows && horizon == _horizon && pitch == _pitch && top == _top && Math.Abs(dpi - _dpi) < 1e-4)
            return false;
        (_cols, _rows, _horizon, _pitch, _top, _dpi) = (cols, rows, horizon, pitch, top, dpi);
        RebuildSnappedLuts();
        _cells = null;
        _fullOffShape = BuildFullGridShape();
        return true;
    }

    private double Snap(double v) => Math.Round(v * _dpi, MidpointRounding.AwayFromZero) / _dpi;

    private void RebuildSnappedLuts()
    {
        double dot = Math.Max(2.0, _pitch * 0.74);
        double pad = (_pitch - dot) / 2.0;
        if (_colLeft.Length != _cols)
        {
            _colLeft = new double[_cols];
            _colRight = new double[_cols];
        }
        for (int x = 0; x < _cols; x++)
        {
            double l = Snap(x * _pitch + pad);
            _colLeft[x] = l;
            _colRight[x] = Snap(l + dot);
        }
        if (_rowTop.Length != _rows)
        {
            _rowTop = new double[_rows];
            _rowBottom = new double[_rows];
        }
        for (int y = 0; y < _rows; y++)
        {
            double t = Snap(_top + y * _pitch + pad);
            _rowTop[y] = t;
            _rowBottom[y] = Snap(t + dot);
        }
    }

    private StreamGeometry BuildFullGridShape()
    {
        var shape = new StreamGeometry();
        using (var context = shape.Open())
            for (int y = 0; y < _rows; y++)
            {
                double top = _rowTop[y];
                double bottom = _rowBottom[y];
                for (int x = 0; x < _cols; x++)
                {
                    double left = _colLeft[x];
                    double right = _colRight[x];
                    context.BeginFigure(new Point(left, top), true, true);
                    context.LineTo(new Point(right, top), false, false);
                    context.LineTo(new Point(right, bottom), false, false);
                    context.LineTo(new Point(left, bottom), false, false);
                }
            }
        shape.Freeze();
        return shape;
    }

    // Works out the frame for the current tick and scene. On opaque wells _shapes[0] stays the static full grid
    // and only active layers (1..LayerCount-1) that changed are rebuilt in a single counting-sort pass.
    private bool Advance()
    {
        if (_cols == 0) return true;
        int total = _cols * _rows;
        if (_spare is null || _spare.Length != total) _spare = new WeatherDotLayer[total];
        WeatherDotSky.RenderScene(_cols, _rows, _horizon, in _scene, _tick, _spare.AsSpan());
        Span<bool> changed = stackalloc bool[LayerCount];
        bool any = false;
        bool staticOff = _palette.OpaqueWell;
        if (_cells is null || _cells.Length != total) { changed.Fill(true); any = true; }
        else
            for (int i = 0; i < total; i++)
            {
                var was = _cells[i]; var now = _spare[i];
                if (was == now) continue;
                changed[(int)was] = changed[(int)now] = true; any = true;
            }
        if (!any) return false;
        (_cells, _spare) = (_spare, _cells);
        int firstLayer = staticOff ? 1 : 0;
        if (staticOff)
            _shapes[0] = _fullOffShape ??= BuildFullGridShape();

        // Single-pass bucketing across all dirty layers (zero per-frame heap allocations).
        Span<int> counts = stackalloc int[LayerCount];
        var cells = _cells;
        for (int i = 0; i < total; i++)
        {
            int layer = (int)cells[i];
            if (layer >= firstLayer && changed[layer]) counts[layer]++;
        }

        Span<int> starts = stackalloc int[LayerCount];
        Span<int> write = stackalloc int[LayerCount];
        int packedTotal = 0;
        for (int layer = firstLayer; layer < LayerCount; layer++)
        {
            starts[layer] = packedTotal;
            write[layer] = packedTotal;
            packedTotal += counts[layer];
        }

        if (_bucketCells.Length < packedTotal) _bucketCells = new int[Math.Max(packedTotal, total)];
        if (packedTotal > 0)
        {
            for (int i = 0; i < total; i++)
            {
                int layer = (int)cells[i];
                if (layer >= firstLayer && changed[layer])
                    _bucketCells[write[layer]++] = i;
            }
        }

        for (int layer = firstLayer; layer < LayerCount; layer++)
        {
            if (!changed[layer]) continue;
            int cnt = counts[layer];
            if (cnt == 0) { _shapes[layer] = null; continue; }
            _shapes[layer] = BuildBucketShape(_bucketCells.AsSpan(starts[layer], cnt));
        }
        return true;
    }

    private StreamGeometry BuildBucketShape(ReadOnlySpan<int> indices)
    {
        var shape = new StreamGeometry();
        int cols = _cols;
        using (var context = shape.Open())
        {
            foreach (int idx in indices)
            {
                int y = idx / cols;
                int x = idx - y * cols;
                double left = _colLeft[x], right = _colRight[x];
                double top = _rowTop[y], bottom = _rowBottom[y];
                context.BeginFigure(new Point(left, top), true, true);
                context.LineTo(new Point(right, top), false, false);
                context.LineTo(new Point(right, bottom), false, false);
                context.LineTo(new Point(left, bottom), false, false);
            }
        }
        shape.Freeze();
        return shape;
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 4 || h <= 4) return;
        if (Fit(w, h) || _cells is null) Advance();
        for (int layer = 0; layer < LayerCount; layer++)
            if (_shapes[layer] is { } shape) dc.DrawGeometry(_palette.SkyLayer((WeatherDotLayer)layer), null, shape);
    }
}
