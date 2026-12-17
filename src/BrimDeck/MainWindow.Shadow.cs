using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BrimDeck.Core;

namespace BrimDeck;

// Pure-CPU 3-slice blurred shadow for the collapsed island (Notch/Capsule).
// Eliminates WPF's DropShadowEffect (which loaded D3DCompiler_47_cor3.dll and ran a 14px CPU Gaussian blur
// across 2200x100 pixels on every frame of lyric width changes) and eliminates the 880 KB ShadowHost BitmapCache.
// Left and right caps are blurred once per (height, corners, shoulder, theme, dpi); horizontal width changes
// stretch the 1px middle slice with zero re-blurring and ~15 KB memory.
public sealed class CompactShadowView : FrameworkElement
{
    private double _blur = 14, _depth = 4, _shadowOpacity = 0.28, _shoulder;
    private Color _color = Colors.Black;
    private CornerRadius _corners = new(0, 0, 12, 12);
    private bool _occludeInterior = true;

    private readonly record struct SliceKey(double Dpi, int HPx, int TlQ, int TrQ, int BlQ, int BrQ, int ShQ, int BlurQ, int DepthQ, uint Argb);
    private sealed record Slices(
        bool NineSlice,
        BitmapSource Left, BitmapSource Mid, BitmapSource? MidTop, BitmapSource? MidBottom, BitmapSource Right,
        BitmapSource? TL, BitmapSource? T, BitmapSource? TR, BitmapSource? L, BitmapSource? C, BitmapSource? R, BitmapSource? BL, BitmapSource? B, BitmapSource? BR,
        double PadDip, double DepthDip, double LeftDip, double RightDip, double TotalHDip, double TopDip, double BotDip,
        double MidTopHDip, double MidBottomYDip, double MidBottomHDip)
    {
        // SliceVisualLayer retains its drawing by identity. Width changes only move its caps.
        public ReboundSlices.Slice3? Rebound;
    }
    private static readonly Dictionary<SliceKey, Slices> Cache = [];

    public double ShadowReach => _shadowOpacity > 0 ? _blur + _depth : 0;

    internal void SetOpaqueInterior(bool opaque)
    {
        if (_occludeInterior == opaque) return;
        _occludeInterior = opaque;
        InvalidateVisual();
    }

    internal void ApplyTheme(PanelPalette palette)
    {
        var effects = palette.Effects;
        var color = PanelTheme.ToColor(palette["shadow"]);
        if (_color == color && _blur == effects.ShadowBlur && _depth == effects.ShadowDepth && _shadowOpacity == effects.ShadowOpacity) return;
        _color = color;
        _blur = effects.ShadowBlur;
        _depth = effects.ShadowDepth;
        _shadowOpacity = effects.ShadowOpacity;
        InvalidateVisual();
    }

    // Casts the shadow another view casts, in its colors (a notice that takes the island over: IslandNotice).
    internal void CopyFrom(CompactShadowView other)
    {
        if (_color == other._color && _blur == other._blur && _depth == other._depth && _shadowOpacity == other._shadowOpacity
            && _occludeInterior == other._occludeInterior) return;
        _color = other._color;
        _blur = other._blur;
        _depth = other._depth;
        _shadowOpacity = other._shadowOpacity;
        _occludeInterior = other._occludeInterior;
        InvalidateVisual();
    }

    internal void SyncShape(CornerRadius corners, double shoulder)
    {
        if (_corners == corners && _shoulder == shoulder) return;
        _corners = corners;
        _shoulder = shoulder;
        InvalidateVisual();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        InvalidateVisual();
    }

    internal void DrawAt(DrawingContext dc, double x, double y, double w, double h, double dpi)
    {
        if (w <= 2 || h <= 2 || _shadowOpacity <= 0.001) return;
        if (!(dpi > 0) || !double.IsFinite(dpi)) dpi = 1;
        var slices = GetSlices(h, _corners, _shoulder, _blur, _depth, _color, _shadowOpacity, dpi);
        if (slices is null) return;
        DrawSlices(dc, dc, slices, x, y, w, h, _occludeInterior);
    }

    internal ReboundSlices.Slice3? TryGetReboundSlice(double h, double dpi, out double depthDip, out bool occludeInterior)
    {
        depthDip = 0;
        occludeInterior = _occludeInterior;
        if (h <= 2 || _shadowOpacity <= 0.001) return null;
        if (!(dpi > 0) || !double.IsFinite(dpi)) dpi = 1;
        var s = GetSlices(h, _corners, _shoulder, _blur, _depth, _color, _shadowOpacity, dpi);
        if (s is null || s.NineSlice) return null;
        depthDip = s.DepthDip;
        return s.Rebound ??= new ReboundSlices.Slice3(
            s.Left, s.Mid, s.MidTop, s.MidBottom, s.Right,
            s.PadDip, s.PadDip, s.LeftDip, s.RightDip, s.TotalHDip,
            s.MidTopHDip, s.MidBottomYDip, s.MidBottomHDip);
    }

    internal static void ClearCache() => Cache.Clear();

    // The stretched slices (the long run between the two ends) lie in a visual of their own that copies the nearest pixel.
    // They are the same in every column and lie on the display's own rows, so the picture is the same as with WPF's two-way
    // interpolation, which is the slowest way a picture is drawn in software: every frame in which the island changes its
    // width draws the whole run again, and with a song of short lines that interpolation was a quarter of the render
    // thread's work (2026-12-10). The ends keep the interpolation: they move by fractions of a pixel while the width changes.
    private readonly DrawingVisual _run = new();
    public CompactShadowView()
    {
        RenderOptions.SetBitmapScalingMode(_run, BitmapScalingMode.NearestNeighbor);
        AddVisualChild(_run);
    }
    protected override int VisualChildrenCount => 1;
    protected override Visual GetVisualChild(int index) => index == 0 ? _run : throw new ArgumentOutOfRangeException(nameof(index));

    protected override void OnRender(DrawingContext dc)
    {
        using var run = _run.RenderOpen();
        double w = ActualWidth, h = ActualHeight;
        if (w <= 2 || h <= 2 || _shadowOpacity <= 0.001) return;
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (!(dpi > 0) || !double.IsFinite(dpi)) dpi = 1;
        var slices = GetSlices(h, _corners, _shoulder, _blur, _depth, _color, _shadowOpacity, dpi);
        if (slices is null) return;
        DrawSlices(dc, run, slices, 0, 0, w, h, _occludeInterior);
    }

    // run: where the stretched middle slices go (the nearest-pixel visual for the island's own shadow; dc elsewhere).
    private static void DrawSlices(DrawingContext dc, DrawingContext run, Slices slices, double ox, double oy, double w, double h, bool occludeInterior)
    {
        double y = oy - slices.PadDip + slices.DepthDip;
        double leftW = slices.LeftDip, rightW = slices.RightDip;
        double totalW = w + 2 * slices.PadDip;
        if (slices.NineSlice)
        {
            double totalH = h + 2 * slices.PadDip;
            double topH = slices.TopDip, botH = slices.BotDip;
            double x0 = ox - slices.PadDip;
            double midW = Math.Max(0, totalW - leftW - rightW);
            double midH = Math.Max(0, totalH - topH - botH);
            double drawL = midW > 0 ? leftW : totalW * 0.5;
            double drawR = midW > 0 ? rightW : totalW - drawL;
            double drawT = midH > 0 ? topH : totalH * 0.5;
            double drawB = midH > 0 ? botH : totalH - drawT;
            dc.DrawImage(slices.TL!, new Rect(x0, y, drawL, drawT));
            if (midW > 0) run.DrawImage(slices.T!, new Rect(x0 + drawL, y, midW, drawT));
            dc.DrawImage(slices.TR!, new Rect(x0 + drawL + midW, y, drawR, drawT));
            if (midH > 0)
            {
                dc.DrawImage(slices.L!, new Rect(x0, y + drawT, drawL, midH));
                if (midW > 0 && !occludeInterior) run.DrawImage(slices.C!, new Rect(x0 + drawL, y + drawT, midW, midH));
                dc.DrawImage(slices.R!, new Rect(x0 + drawL + midW, y + drawT, drawR, midH));
            }
            dc.DrawImage(slices.BL!, new Rect(x0, y + drawT + midH, drawL, drawB));
            if (midW > 0) run.DrawImage(slices.B!, new Rect(x0 + drawL, y + drawT + midH, midW, drawB));
            dc.DrawImage(slices.BR!, new Rect(x0 + drawL + midW, y + drawT + midH, drawR, drawB));
            return;
        }
        double fixedH = slices.TotalHDip;
        double xStart = ox - slices.PadDip;
        if (leftW + rightW >= totalW)
        {
            double half = totalW * 0.5;
            dc.DrawImage(slices.Left, new Rect(xStart, y, half, fixedH));
            dc.DrawImage(slices.Right, new Rect(xStart + half, y, totalW - half, fixedH));
            return;
        }
        double midX = xStart + leftW;
        double midSpan = totalW - leftW - rightW;
        dc.DrawImage(slices.Left, new Rect(xStart, y, leftW, fixedH));
        if (midSpan > 0)
        {
            if (occludeInterior && (slices.MidTop is not null || slices.MidBottom is not null))
            {
                if (slices.MidTop is not null) run.DrawImage(slices.MidTop, new Rect(midX, y, midSpan, slices.MidTopHDip));
                if (slices.MidBottom is not null) run.DrawImage(slices.MidBottom, new Rect(midX, y + slices.MidBottomYDip, midSpan, slices.MidBottomHDip));
            }
            else
            {
                run.DrawImage(slices.Mid, new Rect(midX, y, midSpan, fixedH));
            }
        }
        dc.DrawImage(slices.Right, new Rect(midX + midSpan, y, rightW, fixedH));
    }

    private static Slices? GetSlices(double hDip, CornerRadius corners, double shoulderDip, double blurDip, double depthDip, Color color, double opacity, double dpi)
    {
        int hPx = Math.Max(2, (int)Math.Round(hDip * dpi));
        int blurQ = Math.Max(0, (int)Math.Round(blurDip * dpi));
        int depthQ = (int)Math.Round(depthDip * dpi);
        int tlQ = Math.Max(0, (int)Math.Round(corners.TopLeft * dpi));
        int trQ = Math.Max(0, (int)Math.Round(corners.TopRight * dpi));
        int blQ = Math.Max(0, (int)Math.Round(corners.BottomLeft * dpi));
        int brQ = Math.Max(0, (int)Math.Round(corners.BottomRight * dpi));
        int shQ = Math.Max(0, (int)Math.Round(shoulderDip * dpi));
        byte effA = (byte)Math.Clamp(Math.Round(color.A * opacity), 0, 255);
        if (effA == 0) return null;
        uint argb = ((uint)effA << 24) | ((uint)color.R << 16) | ((uint)color.G << 8) | color.B;
        // 3-pass separable box blur approximating WPF DropShadowEffect's Gaussian (sigma ~ blur/3).
        double sigma = blurQ / 3.0;
        int radius = Math.Max(0, (int)Math.Round((Math.Sqrt(4.0 * sigma * sigma + 1.0) - 1.0) * 0.5));
        int pad = radius * 3 + 2;
        double inset = Math.Max(1.0, dpi);
        // Each cap must hold every curve of its side. With shoulders the side edge stands at x = shoulder and the bottom corner
        // curves from there, so the curves reach shoulder + corner; a cap of only the larger of the two let the middle span, which
        // leaves out the shadow under an opaque island, start inside the bottom corner and cut a notch out of its shadow.
        double sideCurve = Math.Max(Math.Max(blQ, brQ), shQ > 0 ? 0 : Math.Max(tlQ, trQ));
        int capShape = Math.Max(4, (int)Math.Ceiling(shQ + sideCurve + inset + 2));
        // For tall surfaces (expanded panel and expand/collapse animations), use a height-independent 9-slice
        // so height animations never re-blur on the UI thread. Collapsed bars (hPx <= 2*capShape+4) use exact 3-slice.
        bool nineSlice = hPx > capShape * 2 + 4;
        int keyH = nineSlice ? -1 : hPx;
        var key = new SliceKey(dpi, keyH, tlQ, trQ, blQ, brQ, shQ, blurQ, depthQ, argb);
        if (Cache.TryGetValue(key, out var cached)) return cached;
        if (Cache.Count >= 32) Cache.Clear();

        int capTotal = capShape + pad;
        int sampleW = capTotal * 2 + 4;
        int sampleH = nineSlice ? capTotal * 2 + 4 : hPx + 2 * pad;
        int shapeH = nineSlice ? sampleH - 2 * pad : hPx;

        var alpha = new byte[sampleW * sampleH];
        double sh = Math.Clamp(shQ, 0, Math.Min(sampleW * 0.25, shapeH * 0.5));
        double leftEdge = pad + inset + sh;
        double rightEdge = sampleW - pad - inset - sh;
        double topEdge = pad + (sh > 0 ? 0 : inset);
        double botEdge = pad + shapeH - inset;
        double rTl = sh > 0 ? 0 : Math.Min(Math.Max(0, tlQ - inset), (botEdge - topEdge) * 0.5);
        double rTr = sh > 0 ? 0 : Math.Min(Math.Max(0, trQ - inset), (botEdge - topEdge) * 0.5);
        double rBl = Math.Min(Math.Max(0, blQ - inset), (botEdge - topEdge) * 0.5);
        double rBr = Math.Min(Math.Max(0, brQ - inset), (botEdge - topEdge) * 0.5);

        for (int y = 0; y < sampleH; y++)
        {
            double py = y + 0.5;
            if (py < topEdge || py > botEdge) continue;
            int row = y * sampleW;
            for (int x = 0; x < sampleW; x++)
            {
                double px = x + 0.5;
                if (px < leftEdge || px > rightEdge) continue;
                bool inside = true;
                if (rTl > 0 && px < leftEdge + rTl && py < topEdge + rTl)
                { double dx = leftEdge + rTl - px, dy = topEdge + rTl - py; inside = dx * dx + dy * dy <= rTl * rTl; }
                else if (rTr > 0 && px > rightEdge - rTr && py < topEdge + rTr)
                { double dx = px - (rightEdge - rTr), dy = topEdge + rTr - py; inside = dx * dx + dy * dy <= rTr * rTr; }
                else if (rBl > 0 && px < leftEdge + rBl && py > botEdge - rBl)
                { double dx = leftEdge + rBl - px, dy = py - (botEdge - rBl); inside = dx * dx + dy * dy <= rBl * rBl; }
                else if (rBr > 0 && px > rightEdge - rBr && py > botEdge - rBr)
                { double dx = px - (rightEdge - rBr), dy = py - (botEdge - rBr); inside = dx * dx + dy * dy <= rBr * rBr; }
                if (inside) alpha[row + x] = 255;
            }
        }

        if (radius > 0)
        {
            var tmp = new byte[sampleW * sampleH];
            for (int pass = 0; pass < 3; pass++)
            {
                BlurH(alpha, tmp, sampleW, sampleH, radius);
                BlurV(tmp, alpha, sampleW, sampleH, radius);
            }
        }

        BitmapSource Slice(int x0, int sw, int y0 = 0, int shPx = -1)
        {
            if (shPx < 0) shPx = sampleH;
            var buf = new byte[sw * shPx * 4];
            for (int y = 0; y < shPx; y++)
            {
                int sRow = (y + y0) * sampleW + x0, dRow = y * sw * 4;
                for (int x = 0; x < sw; x++)
                {
                    int a = (alpha[sRow + x] * effA + 127) / 255;
                    if (a == 0) continue;
                    int o = dRow + x * 4;
                    buf[o] = (byte)((color.B * a + 127) / 255);
                    buf[o + 1] = (byte)((color.G * a + 127) / 255);
                    buf[o + 2] = (byte)((color.R * a + 127) / 255);
                    buf[o + 3] = (byte)a;
                }
            }
            var bmp = BitmapSource.Create(sw, shPx, 96 * dpi, 96 * dpi, PixelFormats.Pbgra32, null, buf, sw * 4);
            bmp.Freeze();
            return bmp;
        }

        if (nineSlice)
        {
            int mx = sampleW / 2, my = sampleH / 2;
            var tl = Slice(0, capTotal, 0, capTotal);
            var t = Slice(mx, 1, 0, capTotal);
            var tr = Slice(sampleW - capTotal, capTotal, 0, capTotal);
            var l = Slice(0, capTotal, my, 1);
            var c = Slice(mx, 1, my, 1);
            var r = Slice(sampleW - capTotal, capTotal, my, 1);
            var bl = Slice(0, capTotal, sampleH - capTotal, capTotal);
            var b = Slice(mx, 1, sampleH - capTotal, capTotal);
            var br = Slice(sampleW - capTotal, capTotal, sampleH - capTotal, capTotal);
            var made9 = new Slices(true, tl, c, null, null, tr, tl, t, tr, l, c, r, bl, b, br,
                pad / dpi, depthQ / dpi, capTotal / dpi, capTotal / dpi, sampleH / dpi, capTotal / dpi, capTotal / dpi, 0, 0, 0);
            return Cache[key] = made9;
        }

        var leftBmp = Slice(0, capTotal);
        var midBmp = Slice(sampleW / 2, 1);
        var rightBmp = Slice(sampleW - capTotal, capTotal);
        // For opaque islands, split the 1px middle slice into just the halo above (y < topHole) and below (y >= botHole),
        // skipping the occluded interior strip where all the moving compact content lives.
        int topHole = Math.Clamp(pad - depthQ + 2, 0, sampleH);
        int botHole = Math.Clamp(pad - depthQ + hPx - 2, topHole, sampleH);
        BitmapSource? midTop = topHole > 0 ? Slice(sampleW / 2, 1, 0, topHole) : null;
        BitmapSource? midBot = botHole < sampleH ? Slice(sampleW / 2, 1, botHole, sampleH - botHole) : null;
        var made = new Slices(false, leftBmp, midBmp, midTop, midBot, rightBmp, null, null, null, null, null, null, null, null, null,
            pad / dpi, depthQ / dpi, capTotal / dpi, capTotal / dpi, sampleH / dpi, 0, 0,
            topHole / dpi, botHole / dpi, (sampleH - botHole) / dpi);
        return Cache[key] = made;
    }

    private static void BlurH(byte[] src, byte[] dst, int w, int h, int r)
    {
        int span = 2 * r + 1;
        for (int y = 0; y < h; y++)
        {
            int row = y * w, sum = 0;
            for (int k = -r; k <= r; k++) sum += src[row + Math.Clamp(k, 0, w - 1)];
            for (int x = 0; x < w; x++)
            {
                dst[row + x] = (byte)((sum + r) / span);
                sum += src[row + Math.Clamp(x + r + 1, 0, w - 1)] - src[row + Math.Clamp(x - r, 0, w - 1)];
            }
        }
    }

    private static void BlurV(byte[] src, byte[] dst, int w, int h, int r)
    {
        int span = 2 * r + 1;
        for (int x = 0; x < w; x++)
        {
            int sum = 0;
            for (int k = -r; k <= r; k++) sum += src[Math.Clamp(k, 0, h - 1) * w + x];
            for (int y = 0; y < h; y++)
            {
                dst[y * w + x] = (byte)((sum + r) / span);
                sum += src[Math.Clamp(y + r + 1, 0, h - 1) * w + x] - src[Math.Clamp(y - r, 0, h - 1) * w + x];
            }
        }
    }
}

public partial class MainWindow
{
    private void InitializeShadow()
    {
        var corners = DependencyPropertyDescriptor.FromProperty(Border.CornerRadiusProperty, typeof(IslandBorder));
        var shoulders = DependencyPropertyDescriptor.FromProperty(IslandBorder.ShoulderRadiusProperty, typeof(IslandBorder));
        var surfOp = DependencyPropertyDescriptor.FromProperty(IslandBorder.SurfaceOpacityProperty, typeof(IslandBorder));
        void ShapeChanged(object? sender, EventArgs e)
        {
            IslandShadow.SyncShape(Island.CornerRadius, Island.ShoulderRadius);
            IslandShadow.SetOpaqueInterior(Island.SurfaceOpacity >= 1 && Island.Background is SolidColorBrush b && b.Color.A == 255 && b.Opacity >= 1);
        }
        corners.AddValueChanged(Island, ShapeChanged);
        shoulders.AddValueChanged(Island, ShapeChanged);
        surfOp.AddValueChanged(Island, ShapeChanged);
        ShapeChanged(null, EventArgs.Empty);
        Closed += (_, _) =>
        {
            corners.RemoveValueChanged(Island, ShapeChanged);
            shoulders.RemoveValueChanged(Island, ShapeChanged);
            surfOp.RemoveValueChanged(Island, ShapeChanged);
        };
    }

    private void UpdateShadowCacheForSurface() { }
    private void FitShadowCache(double scale) => IslandShadow.InvalidateVisual();

    internal static readonly double SystemScale = GetDpiForSystem() is var dpi and > 0 ? dpi / 96d : 1;
    [DllImport("user32")] private static extern uint GetDpiForSystem();
}
