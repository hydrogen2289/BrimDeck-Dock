using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BrimDeck.Core;
using BrimDeck.Core.Notices;

namespace BrimDeck;

// Pure-CPU 3-slice bitmaps for the rebound notice's shade, backlight glow, edge light, and island body end caps.
// Eliminates WPF's BlurEffect (which ran multi-pass CPU shaders on RenderingBias.Quality), RenderTargetBitmap /
// CroppedBitmap allocations, and per-frame IslandBorder Bezier/Pen tessellation & layout passes.
//
// Shape alpha fields are computed once per (form, height, shoulder, corners, dpi) and cached; recoloring the glow
// or edge light for a different notification accent takes < 0.1 ms with zero re-blurring.
internal static class ReboundSlices
{
    private const double EdgeMost = 0.9;
    private const double EdgeInset = 1.25;

    internal sealed record Slice3(
        BitmapSource Left,
        BitmapSource Mid,
        BitmapSource? MidTop,
        BitmapSource? MidBottom,
        BitmapSource Right,
        double PadDip,
        double TopPadDip,
        double LeftDip,
        double RightDip,
        double TotalHDip,
        double MidTopHDip,
        double MidBottomYDip,
        double MidBottomHDip);

    internal sealed record BodySlice(
        BitmapSource Left,
        BitmapSource Right,
        double CapDip,
        double HeightDip,
        Geometry? LeftClip,
        Geometry? RightClip,
        double MidTopRimDip,
        double MidBottomRimDip,
        Brush? MidFill,
        Brush? TopRimBrush,
        Brush? BottomRimBrush);

    private readonly record struct ShapeKey(
        IslandForm Form,
        int HPx,
        int ShQ,
        int TlQ,
        int TrQ,
        int BlQ,
        int BrQ,
        int KQ,
        int DpiQ);

    private readonly record struct ColorSliceKey(ShapeKey Shape, uint Argb, int Kind); // Kind: 1=Glow, 2=Edge

    private readonly record struct BodyKey(
        IslandForm Form,
        int HPx,
        int ShQ,
        int TlQ,
        int TrQ,
        int BlQ,
        int BrQ,
        int DpiQ,
        int PixelQ,
        int RimQ,
        int TopRimQ,
        uint SurfaceArgb,
        uint GradTopArgb,
        uint GradBotArgb,
        uint RimArgb,
        uint BevelArgb,
        int SurfOpQ,
        int RimOpQ);

    private sealed class ShapeMasks
    {
        public int SampleW, ShadeH, GlowH, EdgeH;
        public int ShadePadPx, ShadeTopPadPx, GlowPadPx, GlowTopPadPx;
        public int CapShapePx, ShadeCapTotalPx, GlowCapTotalPx;
        public double Dpi;
        public byte[] ShadeAlpha = [];
        public byte[] GlowAlpha = [];
        public byte[] EdgeAlpha = [];
        public int ShadeTopHole, ShadeBotHole;
        public int GlowTopHole, GlowBotHole;
        public int EdgeTopH, EdgeBotY;
        public Slice3? ShadeSlice;
    }

    private static readonly Dictionary<ShapeKey, ShapeMasks> MasksCache = [];
    private static readonly Dictionary<ColorSliceKey, Slice3> ColorCache = [];
    private static readonly Dictionary<BodyKey, BodySlice> BodyCache = [];

    internal static void ClearCaches()
    {
        MasksCache.Clear();
        ColorCache.Clear();
        BodyCache.Clear();
    }

    internal static Slice3? GetShade(IslandForm form, double hDip, double shoulderDip, CornerRadius corners, double k, double dpi)
    {
        var masks = GetMasks(form, hDip, shoulderDip, corners, k, dpi);
        if (masks is null) return null;
        return masks.ShadeSlice ??= BuildColoredSlice(
            masks.ShadeAlpha, masks.SampleW, masks.ShadeH,
            masks.ShadeCapTotalPx, masks.ShadePadPx, masks.ShadeTopPadPx,
            masks.ShadeTopHole, masks.ShadeBotHole,
            Colors.Black, masks.Dpi);
    }

    internal static Slice3? GetGlow(IslandForm form, double hDip, double shoulderDip, CornerRadius corners, double k, double dpi, Color light)
    {
        var masks = GetMasks(form, hDip, shoulderDip, corners, k, dpi);
        if (masks is null) return null;
        var shapeKey = MakeShapeKey(form, hDip, shoulderDip, corners, k, dpi);
        uint argb = PackArgb(255, light.R, light.G, light.B);
        var key = new ColorSliceKey(shapeKey, argb, 1);
        if (ColorCache.TryGetValue(key, out var cached)) return cached;
        if (ColorCache.Count >= 16) ColorCache.Clear();
        return ColorCache[key] = BuildColoredSlice(
            masks.GlowAlpha, masks.SampleW, masks.GlowH,
            masks.GlowCapTotalPx, masks.GlowPadPx, masks.GlowTopPadPx,
            masks.GlowTopHole, masks.GlowBotHole,
            Color.FromRgb(light.R, light.G, light.B), masks.Dpi);
    }

    internal static Slice3? GetEdge(IslandForm form, double hDip, double shoulderDip, CornerRadius corners, double k, double dpi, Color edgeColor)
    {
        var masks = GetMasks(form, hDip, shoulderDip, corners, k, dpi);
        if (masks is null) return null;
        var shapeKey = MakeShapeKey(form, hDip, shoulderDip, corners, k, dpi);
        uint argb = PackArgb(255, edgeColor.R, edgeColor.G, edgeColor.B);
        var key = new ColorSliceKey(shapeKey, argb, 2);
        if (ColorCache.TryGetValue(key, out var cached)) return cached;
        if (ColorCache.Count >= 16) ColorCache.Clear();
        return ColorCache[key] = BuildEdgeSlice(masks, Color.FromRgb(edgeColor.R, edgeColor.G, edgeColor.B));
    }

    // Attempts to build or retrieve cached 3-slice body end caps + middle brush descriptors.
    // Returns null only for themes with horizontal surface/rim gradients, where caller falls back to geometry drawing.
    internal static BodySlice? TryGetBody(
        IslandForm form,
        double hDip,
        double shoulderDip,
        CornerRadius corners,
        double dpi,
        double pixelDip,
        double rimWidth,
        double topRimOpacity,
        Color surfaceColor,
        Brush? gradient,
        Brush rimBrush,
        Brush? bevelBrush,
        double surfaceOpacity,
        double rimOpacity)
    {
        if (form == IslandForm.Line || !(hDip > 2) || !(dpi > 0)) return null;

        // Only vertical (or null) gradients can be stretched horizontally as a 3-slice.
        Color gradTop = default, gradBot = default;
        bool hasVGrad = false;
        if (gradient is not null)
        {
            if (gradient is not LinearGradientBrush lgb
                || lgb.MappingMode != BrushMappingMode.RelativeToBoundingBox
                || Math.Abs(lgb.StartPoint.X - lgb.EndPoint.X) > 1e-4
                || lgb.GradientStops.Count < 2)
                return null;
            hasVGrad = true;
            gradTop = SampleLinearGradient(lgb, 0);
            gradBot = SampleLinearGradient(lgb, 1);
        }

        // Only solid rim brushes can be stretched horizontally as a 3-slice.
        if (rimWidth > 0 && rimBrush is not SolidColorBrush) return null;
        Color rimCol = rimBrush is SolidColorBrush rsb ? ScaleAlpha(rsb.Color, rsb.Opacity) : Colors.Transparent;
        Color bevelCol = bevelBrush is SolidColorBrush bsb ? ScaleAlpha(bsb.Color, bsb.Opacity) : Colors.Transparent;

        int hPx = Math.Max(2, (int)Math.Round(hDip * dpi));
        int shQ = Math.Max(0, (int)Math.Round(shoulderDip * dpi));
        int tlQ = Math.Max(0, (int)Math.Round(corners.TopLeft * dpi));
        int trQ = Math.Max(0, (int)Math.Round(corners.TopRight * dpi));
        int blQ = Math.Max(0, (int)Math.Round(corners.BottomLeft * dpi));
        int brQ = Math.Max(0, (int)Math.Round(corners.BottomRight * dpi));
        int dpiQ = (int)Math.Round(dpi * 100);
        int pixelQ = (int)Math.Round(pixelDip * 100);
        int rimQ = (int)Math.Round(rimWidth * 100);
        int topRimQ = (int)Math.Round(Math.Clamp(topRimOpacity, 0, 1) * 100);
        int surfOpQ = (int)Math.Round(Math.Clamp(surfaceOpacity, 0, 1) * 1000);
        int rimOpQ = (int)Math.Round(Math.Clamp(rimOpacity, 0, 1) * 1000);

        var key = new BodyKey(
            form, hPx, shQ, tlQ, trQ, blQ, brQ, dpiQ, pixelQ, rimQ, topRimQ,
            PackArgb(surfaceColor.A, surfaceColor.R, surfaceColor.G, surfaceColor.B),
            hasVGrad ? PackArgb(gradTop.A, gradTop.R, gradTop.G, gradTop.B) : 0u,
            hasVGrad ? PackArgb(gradBot.A, gradBot.R, gradBot.G, gradBot.B) : 0u,
            PackArgb(rimCol.A, rimCol.R, rimCol.G, rimCol.B),
            PackArgb(bevelCol.A, bevelCol.R, bevelCol.G, bevelCol.B),
            surfOpQ, rimOpQ);

        if (BodyCache.TryGetValue(key, out var cached)) return cached;
        if (BodyCache.Count >= 16) BodyCache.Clear();

        double step = PixelStairs.Step(pixelDip, dpi);
        double sideCurve = Math.Max(Math.Max(corners.BottomLeft, corners.BottomRight), shoulderDip > 0 ? 0 : Math.Max(corners.TopLeft, corners.TopRight));
        int capPx = Math.Max(4, (int)Math.Ceiling((shoulderDip + sideCurve + Math.Max(2, rimWidth + 1) + (step > 0 ? step : 0)) * dpi));
        double capDip = capPx / dpi;
        double hExact = hPx / dpi;

        BitmapSource leftBmp, rightBmp;
        Geometry? leftClip = null, rightClip = null;
        double midTopRim = rimWidth, midBotRim = rimWidth;
        Brush? topRimBrushOut = null, botRimBrushOut = null;

        double surfOp = Math.Clamp(surfaceOpacity, IslandBorder.LeastSurface, 1);
        double effRimOp = Math.Clamp(rimOpacity, 0, 1);
        double topRim = Math.Clamp(topRimOpacity, 0, 1);

        if (step > 0)
        {
            // Pixel theme: stepped outline + bevel rendered once at small reference width, cropped to Left/Right caps.
            double refW = 2 * capDip + Math.Max(8, 4 * step);
            int refPxW = 2 * capPx + Math.Max(8, (int)Math.Ceiling(Math.Max(8, 4 * step) * dpi));
            refW = refPxW / dpi;
            var stairs = BuildPixelStairs(refW, hExact, shoulderDip, corners, step);
            double bevelThick = PixelStairs.Step(rimWidth, dpi);
            midTopRim = bevelThick;
            midBotRim = bevelThick;
            (leftBmp, rightBmp) = RasterizePixelBodyCaps(
                stairs, refPxW, hPx, capPx, dpi, surfaceColor, hasVGrad ? (LinearGradientBrush)gradient! : null,
                surfOp, rimWidth > 0 ? rimCol : Colors.Transparent, bevelBrush is not null ? bevelCol : Colors.Transparent,
                bevelThick, effRimOp, topRim);
            if (stairs.Count >= 3)
            {
                (leftClip, rightClip) = BuildCapClips(stairs, refW, capDip, hExact);
            }
            if (rimWidth > 0 && effRimOp > 0)
            {
                if (topRim > 0) topRimBrushOut = MakeSolid(ScaleAlpha(rimCol, effRimOp * topRim));
                var botCol = bevelBrush is not null ? bevelCol : rimCol;
                botRimBrushOut = MakeSolid(ScaleAlpha(botCol, effRimOp));
            }
        }
        else
        {
            // Smooth capsule or notch: exact SDF anti-aliased Left/Right caps.
            var geom = new ShapeGeom(form == IslandForm.Notch, 2 * capPx + 8, hPx, shQ, tlQ, trQ, blQ, brQ);
            double rimPx = rimWidth * dpi;
            (leftBmp, rightBmp) = RasterizeSmoothBodyCaps(
                geom, capPx, hPx, dpi, surfaceColor, hasVGrad ? (LinearGradientBrush)gradient! : null,
                surfOp, rimCol, rimPx, effRimOp, topRim);
            if (rimWidth > 0 && effRimOp > 0)
            {
                if (topRim > 0) topRimBrushOut = MakeSolid(ScaleAlpha(rimCol, effRimOp * topRim));
                botRimBrushOut = MakeSolid(ScaleAlpha(rimCol, effRimOp));
            }
        }

        // Middle fill brush (solid or vertical composite of surface + vertical gradient)
        Brush midFill;
        if (!hasVGrad)
        {
            midFill = MakeSolid(ScaleAlpha(surfaceColor, surfOp));
        }
        else
        {
            var lgb = (LinearGradientBrush)gradient!;
            var composed = new LinearGradientBrush { MappingMode = BrushMappingMode.RelativeToBoundingBox, StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
            for (int i = 0; i <= 4; i++)
            {
                double t = i / 4.0;
                Color g = SampleLinearGradient(lgb, t);
                Color c = CompositeOver(surfaceColor, g);
                composed.GradientStops.Add(new GradientStop(ScaleAlpha(c, surfOp), t));
            }
            composed.Freeze();
            midFill = composed;
        }

        return BodyCache[key] = new BodySlice(
            leftBmp, rightBmp, capDip, hExact, leftClip, rightClip,
            midTopRim, midBotRim, midFill, topRimBrushOut, botRimBrushOut);
    }

    private static ShapeKey MakeShapeKey(IslandForm form, double hDip, double shoulderDip, CornerRadius corners, double k, double dpi)
        => new(
            form,
            Math.Max(2, (int)Math.Round(hDip * dpi)),
            Math.Max(0, (int)Math.Round(shoulderDip * dpi)),
            Math.Max(0, (int)Math.Round(corners.TopLeft * dpi)),
            Math.Max(0, (int)Math.Round(corners.TopRight * dpi)),
            Math.Max(0, (int)Math.Round(corners.BottomLeft * dpi)),
            Math.Max(0, (int)Math.Round(corners.BottomRight * dpi)),
            Math.Max(1, (int)Math.Round(k * 100)),
            Math.Max(1, (int)Math.Round(dpi * 100)));

    private static ShapeMasks? GetMasks(IslandForm form, double hDip, double shoulderDip, CornerRadius corners, double k, double dpi)
    {
        if (form == IslandForm.Line || !(hDip > 2) || !(dpi > 0)) return null;
        var key = MakeShapeKey(form, hDip, shoulderDip, corners, k, dpi);
        if (MasksCache.TryGetValue(key, out var cached)) return cached;
        if (MasksCache.Count >= 8) MasksCache.Clear();

        bool notch = form == IslandForm.Notch;
        int hPx = key.HPx;
        double kd = k * dpi;

        // Blur radii (3-pass box blur approximating Gaussian sigma)
        double shadeSigma = 5.5 * kd;
        int shadeR = Math.Max(0, (int)Math.Round((Math.Sqrt(4.0 * shadeSigma * shadeSigma + 1.0) - 1.0) * 0.5));
        int shadePad = shadeR * 3 + Math.Max(2, (int)Math.Ceiling(2.5 * kd));
        int shadeTopPad = notch ? 0 : shadePad;

        double glowSigma = 3.2 * kd;
        int glowR = Math.Max(0, (int)Math.Round((Math.Sqrt(4.0 * glowSigma * glowSigma + 1.0) - 1.0) * 0.5));
        double wideHalf = (notch ? 6.0 : 5.0) * kd;
        double coreHalf = (notch ? 1.9 : 1.7) * kd;
        int glowPad = glowR * 3 + (int)Math.Ceiling(wideHalf) + 2;
        int glowTopPad = notch ? 0 : glowPad;

        double sideCurve = Math.Max(Math.Max(key.BlQ, key.BrQ), key.ShQ > 0 ? 0 : Math.Max(key.TlQ, key.TrQ));
        // Cap width needs enough horizontal span for curves + lateral fade from 0.6 at outer end to 1.0 at middle.
        int capShape = Math.Max(8, (int)Math.Ceiling(key.ShQ + sideCurve + 4 * dpi));
        int maxPad = Math.Max(shadePad, glowPad);
        int sampleW = 2 * (capShape + maxPad) + 8;
        int shadeCapTotal = capShape + shadePad;
        int glowCapTotal = capShape + glowPad;

        int shadeH = hPx + shadeTopPad + shadePad;
        int glowH = hPx + glowTopPad + glowPad;
        int edgeH = hPx;

        // Reference island width inside sampleW: from x = maxPad to x = sampleW - maxPad
        int refW = sampleW - 2 * maxPad;
        var geom = new ShapeGeom(notch, refW, hPx, key.ShQ, key.TlQ, key.TrQ, key.BlQ, key.BrQ);
        double notchMaskStart = 1.0 * kd;
        double notchMaskEnd = Math.Max(2.0 * kd, key.ShQ * 7.0 / 16.0);

        // 1) Shade alpha field: outline grown by 2*k, blurred with sigma = 5.5*k
        int shadeW = 2 * shadeCapTotal + 8;
        int shadeRefW = shadeW - 2 * shadePad;
        var shadeGeom = new ShapeGeom(notch, shadeRefW, hPx, key.ShQ, key.TlQ, key.TrQ, key.BlQ, key.BrQ);
        var shadeBuf = new byte[shadeW * shadeH];
        double shadeGrow = 2.0 * kd;
        int shadeHalfW = (shadeW + 1) / 2;
        for (int y = 0; y < shadeH; y++)
        {
            double py = y + 0.5 - shadeTopPad;
            if (notch && py < 0) continue;
            int row = y * shadeW;
            for (int x = 0; x < shadeHalfW; x++)
            {
                double px = x + 0.5 - shadePad;
                double sd = shadeGeom.SignedDistance(px, py) - shadeGrow;
                if (sd < 0.5)
                {
                    byte a = sd <= -0.5 ? (byte)255 : (byte)Math.Clamp(Math.Round((0.5 - sd) * 255), 0, 255);
                    shadeBuf[row + x] = a;
                    shadeBuf[row + (shadeW - 1 - x)] = a;
                }
            }
        }
        if (shadeR > 0) BoxBlur3(shadeBuf, shadeW, shadeH, shadeR);

        // 2) Glow alpha field: blurred wide stroke + crisp core stroke, with notch top fade and lateral 0.6->1.0 fade
        int glowW = 2 * glowCapTotal + 8;
        int glowRefW = glowW - 2 * glowPad;
        var glowGeom = new ShapeGeom(notch, glowRefW, hPx, key.ShQ, key.TlQ, key.TrQ, key.BlQ, key.BrQ);
        var glowWide = new byte[glowW * glowH];
        var glowCore = new byte[glowW * glowH];
        int glowHalfW = (glowW + 1) / 2;
        for (int y = 0; y < glowH; y++)
        {
            double py = y + 0.5 - glowTopPad;
            if (notch && py < 0) continue;
            double vMask = notch ? Math.Clamp((py - notchMaskStart) / Math.Max(1e-6, notchMaskEnd - notchMaskStart), 0, 1) : 1.0;
            if (vMask <= 0) continue;
            int row = y * glowW;
            for (int x = 0; x < glowHalfW; x++)
            {
                double px = x + 0.5 - glowPad;
                double d = Math.Abs(glowGeom.OpenDistance(px, py));
                if (d < wideHalf + 0.5)
                {
                    double covW = Math.Clamp(wideHalf + 0.5 - d, 0, 1);
                    byte aw = (byte)Math.Clamp(Math.Round(covW * vMask * 255), 0, 255);
                    glowWide[row + x] = aw;
                    glowWide[row + (glowW - 1 - x)] = aw;
                }
                if (d < coreHalf + 0.5)
                {
                    double covC = Math.Clamp(coreHalf + 0.5 - d, 0, 1);
                    byte ac = (byte)Math.Clamp(Math.Round(covC * vMask * 255), 0, 255);
                    glowCore[row + x] = ac;
                    glowCore[row + (glowW - 1 - x)] = ac;
                }
            }
        }
        if (glowR > 0) BoxBlur3(glowWide, glowW, glowH, glowR);

        // Combine wide + core and apply lateral fade (0.6 at outer ends -> 1.0 by inner edge of cap)
        var glowCombined = new byte[glowW * glowH];
        for (int x = 0; x < glowHalfW; x++)
        {
            double lat = LateralFade(x, glowPad, glowCapTotal, notch);
            for (int y = 0; y < glowH; y++)
            {
                int idx = y * glowW + x;
                double w = glowWide[idx] / 255.0;
                double c = glowCore[idx] / 255.0;
                double combined = (c + w * (1.0 - c)) * lat;
                byte a = (byte)Math.Clamp(Math.Round(combined * 255), 0, 255);
                glowCombined[idx] = a;
                glowCombined[y * glowW + (glowW - 1 - x)] = a;
            }
        }

        // 3) Edge light alpha field (height = hPx, pad = 0): exact exponential falloff inside outline from EdgeInset..EdgeInset+6
        int edgeW = 2 * capShape + 8;
        var edgeGeom = new ShapeGeom(notch, edgeW, hPx, key.ShQ, key.TlQ, key.TrQ, key.BlQ, key.BrQ);
        var edgeBuf = new byte[edgeW * edgeH];
        int edgeHalfW = (edgeW + 1) / 2;
        double insetPx = EdgeInset * kd;
        double maxEdgePx = (EdgeInset + 6.2) * kd;
        for (int y = 0; y < edgeH; y++)
        {
            double py = y + 0.5;
            double vMask = notch ? Math.Clamp((py - notchMaskStart) / Math.Max(1e-6, notchMaskEnd - notchMaskStart), 0, 1) : 1.0;
            if (vMask <= 0) continue;
            int row = y * edgeW;
            for (int x = 0; x < edgeHalfW; x++)
            {
                double px = x + 0.5;
                double sd = edgeGeom.SignedDistance(px, py);
                if (sd >= -insetPx + 0.5) continue;
                double openIn = -edgeGeom.OpenDistance(px, py);
                if (openIn < insetPx - 0.5 || openIn > maxEdgePx) continue;
                double aa = Math.Clamp(openIn - (insetPx - 0.5), 0, 1);
                double dDip = Math.Max(0, (openIn - insetPx) / kd);
                double intensity = dDip <= 6.0 ? EdgeMost * Math.Exp(-Math.Pow(dDip / 2.2, 1.3)) : 0;
                double lat = LateralFade(x, 0, capShape, notch);
                byte a = (byte)Math.Clamp(Math.Round(intensity * aa * vMask * lat * 255), 0, 255);
                edgeBuf[row + x] = a;
                edgeBuf[row + (edgeW - 1 - x)] = a;
            }
        }

        // Compute occluded interior bands for middle 1px slice (opaque surface skips occluded center pixels).
        int shadeTopHole = Math.Clamp(shadeTopPad + 2, 0, shadeH);
        int shadeBotHole = Math.Clamp(shadeTopPad + hPx - 2, shadeTopHole, shadeH);
        int glowTopHole = Math.Clamp(glowTopPad + 2, 0, glowH);
        int glowBotHole = Math.Clamp(glowTopPad + hPx - 2, glowTopHole, glowH);
        int edgeBand = Math.Clamp((int)Math.Ceiling((EdgeInset + 6.5) * kd), 1, hPx / 2);

        return MasksCache[key] = new ShapeMasks
        {
            SampleW = glowW, // Note: shadeW and edgeW are stored via their capTotals below
            ShadeH = shadeH,
            GlowH = glowH,
            EdgeH = edgeH,
            ShadePadPx = shadePad,
            ShadeTopPadPx = shadeTopPad,
            GlowPadPx = glowPad,
            GlowTopPadPx = glowTopPad,
            CapShapePx = capShape,
            ShadeCapTotalPx = shadeCapTotal,
            GlowCapTotalPx = glowCapTotal,
            Dpi = dpi,
            ShadeAlpha = shadeBuf,
            GlowAlpha = glowCombined,
            EdgeAlpha = edgeBuf,
            ShadeTopHole = shadeTopHole,
            ShadeBotHole = shadeBotHole,
            GlowTopHole = glowTopHole,
            GlowBotHole = glowBotHole,
            EdgeTopH = notch ? 0 : edgeBand,
            EdgeBotY = Math.Max(0, hPx - edgeBand)
        };
    }

    private static double LateralFade(int x, int pad, int capTotal, bool notch)
    {
        if (x <= pad) return 0.6;
        int span = Math.Max(1, capTotal - pad);
        double t = Math.Clamp((x - pad) / (double)span, 0, 1);
        // Smooth transition from 0.6 at outer end to 1.0 at the end of the cap (matching RelativeFade)
        double mid = notch ? 0.72 : 0.78;
        return t < 0.35 ? 0.6 + (mid - 0.6) * (t / 0.35) : mid + (1.0 - mid) * ((t - 0.35) / 0.65);
    }

    private static Slice3 BuildColoredSlice(
        byte[] alpha, int _, int totalH,
        int capTotal, int padPx, int topPadPx,
        int topHole, int botHole,
        Color color, double dpi)
    {
        int bufW = 2 * capTotal + 8;
        int mx = bufW / 2;
        var left = MakePbgra(alpha, bufW, 0, capTotal, 0, totalH, color, dpi);
        var mid = MakePbgra(alpha, bufW, mx, 1, 0, totalH, color, dpi);
        var right = MakePbgra(alpha, bufW, bufW - capTotal, capTotal, 0, totalH, color, dpi);
        BitmapSource? midTop = topHole > 0 ? MakePbgra(alpha, bufW, mx, 1, 0, topHole, color, dpi) : null;
        BitmapSource? midBot = botHole < totalH ? MakePbgra(alpha, bufW, mx, 1, botHole, totalH - botHole, color, dpi) : null;
        return new Slice3(
            left, mid, midTop, midBot, right,
            padPx / dpi, topPadPx / dpi, capTotal / dpi, capTotal / dpi, totalH / dpi,
            topHole / dpi, botHole / dpi, (totalH - botHole) / dpi);
    }

    private static Slice3 BuildEdgeSlice(ShapeMasks masks, Color color)
    {
        int bufW = 2 * masks.CapShapePx + 8;
        int mx = bufW / 2;
        int h = masks.EdgeH;
        double dpi = masks.Dpi;
        var left = MakePbgra(masks.EdgeAlpha, bufW, 0, masks.CapShapePx, 0, h, color, dpi);
        var mid = MakePbgra(masks.EdgeAlpha, bufW, mx, 1, 0, h, color, dpi);
        var right = MakePbgra(masks.EdgeAlpha, bufW, bufW - masks.CapShapePx, masks.CapShapePx, 0, h, color, dpi);
        BitmapSource? midTop = masks.EdgeTopH > 0 ? MakePbgra(masks.EdgeAlpha, bufW, mx, 1, 0, masks.EdgeTopH, color, dpi) : null;
        int botH = h - masks.EdgeBotY;
        BitmapSource? midBot = botH > 0 ? MakePbgra(masks.EdgeAlpha, bufW, mx, 1, masks.EdgeBotY, botH, color, dpi) : null;
        return new Slice3(
            left, mid, midTop, midBot, right,
            0, 0, masks.CapShapePx / dpi, masks.CapShapePx / dpi, h / dpi,
            masks.EdgeTopH / dpi, masks.EdgeBotY / dpi, botH / dpi);
    }

    private static BitmapSource MakePbgra(byte[] alpha, int srcW, int x0, int sw, int y0, int sh, Color color, double dpi)
    {
        var buf = new byte[sw * sh * 4];
        byte r = color.R, g = color.G, b = color.B;
        for (int y = 0; y < sh; y++)
        {
            int sRow = (y + y0) * srcW + x0;
            int dRow = y * sw * 4;
            for (int x = 0; x < sw; x++)
            {
                int a = alpha[sRow + x];
                if (a == 0) continue;
                int o = dRow + x * 4;
                buf[o] = (byte)((b * a + 127) / 255);
                buf[o + 1] = (byte)((g * a + 127) / 255);
                buf[o + 2] = (byte)((r * a + 127) / 255);
                buf[o + 3] = (byte)a;
            }
        }
        var bmp = BitmapSource.Create(sw, sh, 96 * dpi, 96 * dpi, PixelFormats.Pbgra32, null, buf, sw * 4);
        bmp.Freeze();
        return bmp;
    }

    private static (BitmapSource Left, BitmapSource Right) RasterizeSmoothBodyCaps(
        ShapeGeom geom, int capPx, int hPx, double dpi,
        Color surface, LinearGradientBrush? vGrad, double surfOp,
        Color rim, double rimPx, double rimOp, double topRimOp)
    {
        var leftBuf = new byte[capPx * hPx * 4];
        var rightBuf = new byte[capPx * hPx * 4];
        double effRimOp = rimPx > 0 ? rimOp : 0;

        for (int y = 0; y < hPx; y++)
        {
            double py = y + 0.5;
            Color fillCol = vGrad is not null ? CompositeOver(surface, SampleLinearGradient(vGrad, py / hPx)) : surface;
            double fA = (fillCol.A / 255.0) * surfOp;
            double fR = fillCol.R / 255.0, fG = fillCol.G / 255.0, fB = fillCol.B / 255.0;

            double rA = (rim.A / 255.0) * effRimOp;
            double rR = rim.R / 255.0, rG = rim.G / 255.0, rB = rim.B / 255.0;

            int row = y * capPx * 4;
            for (int x = 0; x < capPx; x++)
            {
                double px = x + 0.5;
                double sd = geom.SignedDistance(px, py);
                if (sd >= 0.5) continue;
                double shapeCov = Math.Clamp(0.5 - sd, 0, 1);

                // Base surface
                double outA = fA * shapeCov;
                double outR = fR * outA, outG = fG * outA, outB = fB * outA;

                // Inner rim (clipped to outline)
                if (rA > 0 && rimPx > 0)
                {
                    double rimCov = 0;
                    if (topRimOp >= 0.999)
                    {
                        double inDist = -sd;
                        if (inDist < rimPx + 0.5)
                            rimCov = Math.Clamp(rimPx + 0.5 - inDist, 0, 1) * shapeCov;
                    }
                    else
                    {
                        double openIn = -geom.OpenDistance(px, py);
                        double openCov = openIn < rimPx + 0.5 ? Math.Clamp(rimPx + 0.5 - openIn, 0, 1) * shapeCov : 0;
                        double topCov = topRimOp > 0 && py < rimPx + 0.5 ? Math.Clamp(rimPx + 0.5 - py, 0, 1) * shapeCov * topRimOp : 0;
                        rimCov = Math.Max(openCov, topCov);
                    }
                    if (rimCov > 0)
                    {
                        double sa = rA * rimCov;
                        outR = rR * sa + outR * (1 - sa);
                        outG = rG * sa + outG * (1 - sa);
                        outB = rB * sa + outB * (1 - sa);
                        outA = sa + outA * (1 - sa);
                    }
                }

                byte pb = (byte)Math.Clamp(Math.Round(outB * 255), 0, 255);
                byte pg = (byte)Math.Clamp(Math.Round(outG * 255), 0, 255);
                byte pr = (byte)Math.Clamp(Math.Round(outR * 255), 0, 255);
                byte pa = (byte)Math.Clamp(Math.Round(outA * 255), 0, 255);

                int lo = row + x * 4;
                leftBuf[lo] = pb; leftBuf[lo + 1] = pg; leftBuf[lo + 2] = pr; leftBuf[lo + 3] = pa;

                int ro = row + (capPx - 1 - x) * 4;
                rightBuf[ro] = pb; rightBuf[ro + 1] = pg; rightBuf[ro + 2] = pr; rightBuf[ro + 3] = pa;
            }
        }

        var leftBmp = BitmapSource.Create(capPx, hPx, 96 * dpi, 96 * dpi, PixelFormats.Pbgra32, null, leftBuf, capPx * 4);
        var rightBmp = BitmapSource.Create(capPx, hPx, 96 * dpi, 96 * dpi, PixelFormats.Pbgra32, null, rightBuf, capPx * 4);
        leftBmp.Freeze(); rightBmp.Freeze();
        return (leftBmp, rightBmp);
    }

    private static IReadOnlyList<Point> BuildPixelStairs(double w, double h, double shoulder, CornerRadius corners, double step)
    {
        var smooth = IslandBorder.BuildOutline(w, h, shoulder, corners);
        if (smooth.IsEmpty()) return [];
        var flat = smooth.GetFlattenedPathGeometry(.02, ToleranceType.Absolute);
        var matrix = flat.Transform?.Value ?? Matrix.Identity;
        var edges = new List<((double X, double Y) A, (double X, double Y) B)>();
        foreach (var figure in flat.Figures)
        {
            var pts = new List<Point> { figure.StartPoint };
            foreach (var seg in figure.Segments)
                if (seg is PolyLineSegment poly) pts.AddRange(poly.Points);
                else if (seg is LineSegment line) pts.Add(line.Point);
            for (int i = 0; i < pts.Count; i++)
            {
                Point a = matrix.Transform(pts[i]), b = matrix.Transform(pts[(i + 1) % pts.Count]);
                edges.Add(((a.X, a.Y), (b.X, b.Y)));
            }
        }
        var bounds = smooth.Bounds;
        double curve = Math.Max(Math.Max(Math.Max(corners.TopLeft, corners.TopRight), Math.Max(corners.BottomLeft, corners.BottomRight)), shoulder);
        return [.. PixelStairs.Build(edges, bounds.Left, bounds.Top, bounds.Right, bounds.Bottom, curve, step).Select(p => new Point(p.X, p.Y))];
    }

    private static (Geometry? Left, Geometry? Right) BuildCapClips(IReadOnlyList<Point> stairs, double refW, double capDip, double hDip)
    {
        var poly = new StreamGeometry();
        using (var g = poly.Open())
        {
            g.BeginFigure(stairs[0], true, true);
            for (int i = 1; i < stairs.Count; i++) g.LineTo(stairs[i], true, false);
        }
        poly.Freeze();
        var left = StreamedGeometry.From(Geometry.Combine(poly, new RectangleGeometry(new Rect(0, 0, capDip, hDip)), GeometryCombineMode.Intersect, null));
        var rightRaw = Geometry.Combine(poly, new RectangleGeometry(new Rect(refW - capDip, 0, capDip, hDip)), GeometryCombineMode.Intersect, null);
        var rightClone = rightRaw.Clone();
        rightClone.Transform = new TranslateTransform(-(refW - capDip), 0);
        var right = StreamedGeometry.From(rightClone);
        return (left, right);
    }

    private static (BitmapSource Left, BitmapSource Right) RasterizePixelBodyCaps(
        IReadOnlyList<Point> stairs, int refPxW, int hPx, int capPx, double dpi,
        Color surface, LinearGradientBrush? vGrad, double surfOp,
        Color rim, Color bevel, double bevelThickDip, double rimOp, double topRimOp)
    {
        var full = new byte[refPxW * hPx * 4];
        if (stairs.Count >= 3)
        {
            // Fill orthogonal stepped polygon by horizontal scanlines
            var xs = new List<double>(16);
            for (int y = 0; y < hPx; y++)
            {
                double yd = (y + 0.5) / dpi;
                xs.Clear();
                for (int i = 0; i < stairs.Count; i++)
                {
                    Point a = stairs[i], b = stairs[(i + 1) % stairs.Count];
                    if ((a.Y <= yd && b.Y > yd) || (b.Y <= yd && a.Y > yd))
                        xs.Add(a.X + (yd - a.Y) / (b.Y - a.Y) * (b.X - a.X));
                }
                xs.Sort();
                Color fillCol = vGrad is not null ? CompositeOver(surface, (y + 0.5) / hPx is var t ? SampleLinearGradient(vGrad, t) : default) : surface;
                Color premul = ScaleAlpha(fillCol, surfOp);
                byte pb = (byte)((premul.B * premul.A + 127) / 255);
                byte pg = (byte)((premul.G * premul.A + 127) / 255);
                byte pr = (byte)((premul.R * premul.A + 127) / 255);
                byte pa = premul.A;
                int row = y * refPxW * 4;
                for (int k = 0; k + 1 < xs.Count; k += 2)
                {
                    int x0 = Math.Clamp((int)Math.Floor(xs[k] * dpi + 0.5), 0, refPxW);
                    int x1 = Math.Clamp((int)Math.Floor(xs[k + 1] * dpi + 0.5), 0, refPxW);
                    for (int x = x0; x < x1; x++)
                    {
                        int o = row + x * 4;
                        full[o] = pb; full[o + 1] = pg; full[o + 2] = pr; full[o + 3] = pa;
                    }
                }
            }

            // Paint bevel strips matching IslandBorder.Bevel
            if (bevelThickDip > 0 && rimOp > 0)
            {
                double top = stairs.Min(p => p.Y);
                bool hasBevel = bevel.A > 0;
                Color shadeCol = hasBevel ? bevel : rim;
                for (int i = 0; i < stairs.Count; i++)
                {
                    Point a = stairs[i], b = stairs[(i + 1) % stairs.Count];
                    Rect r;
                    Color c;
                    double op = rimOp;
                    if (Math.Abs(a.Y - b.Y) < 1e-9)
                    {
                        if (a.X < b.X)
                        {
                            bool isTop = Math.Abs(a.Y - top) < 1e-6;
                            if (isTop && topRimOp <= 0) continue;
                            if (isTop) op *= topRimOp;
                            r = new Rect(a.X, a.Y, b.X - a.X, bevelThickDip);
                            c = rim;
                        }
                        else
                        {
                            r = new Rect(b.X, a.Y - bevelThickDip, a.X - b.X, bevelThickDip);
                            c = shadeCol;
                        }
                    }
                    else if (a.Y < b.Y)
                    {
                        r = new Rect(a.X - bevelThickDip, a.Y, bevelThickDip, b.Y - a.Y);
                        c = shadeCol;
                    }
                    else
                    {
                        r = new Rect(a.X, b.Y, bevelThickDip, a.Y - b.Y);
                        c = rim;
                    }
                    BlendRect(full, refPxW, hPx, r, dpi, ScaleAlpha(c, op));
                }
            }
        }

        var leftBmp = CropPbgra(full, refPxW, 0, capPx, hPx, dpi);
        var rightBmp = CropPbgra(full, refPxW, refPxW - capPx, capPx, hPx, dpi);
        return (leftBmp, rightBmp);
    }

    private static void BlendRect(byte[] buf, int w, int h, Rect rectDip, double dpi, Color src)
    {
        if (src.A == 0) return;
        int x0 = Math.Clamp((int)Math.Round(rectDip.Left * dpi), 0, w);
        int x1 = Math.Clamp((int)Math.Round(rectDip.Right * dpi), 0, w);
        int y0 = Math.Clamp((int)Math.Round(rectDip.Top * dpi), 0, h);
        int y1 = Math.Clamp((int)Math.Round(rectDip.Bottom * dpi), 0, h);
        double sa = src.A / 255.0;
        double sr = (src.R / 255.0) * sa, sg = (src.G / 255.0) * sa, sb = (src.B / 255.0) * sa;
        double inv = 1.0 - sa;
        for (int y = y0; y < y1; y++)
        {
            int row = y * w * 4;
            for (int x = x0; x < x1; x++)
            {
                int o = row + x * 4;
                double db = buf[o] / 255.0, dg = buf[o + 1] / 255.0, dr = buf[o + 2] / 255.0, da = buf[o + 3] / 255.0;
                buf[o] = (byte)Math.Clamp(Math.Round((sb + db * inv) * 255), 0, 255);
                buf[o + 1] = (byte)Math.Clamp(Math.Round((sg + dg * inv) * 255), 0, 255);
                buf[o + 2] = (byte)Math.Clamp(Math.Round((sr + dr * inv) * 255), 0, 255);
                buf[o + 3] = (byte)Math.Clamp(Math.Round((sa + da * inv) * 255), 0, 255);
            }
        }
    }

    private static BitmapSource CropPbgra(byte[] full, int fullW, int x0, int sw, int h, double dpi)
    {
        var dst = new byte[sw * h * 4];
        int rowBytes = sw * 4;
        for (int y = 0; y < h; y++)
            Buffer.BlockCopy(full, (y * fullW + x0) * 4, dst, y * rowBytes, rowBytes);
        var bmp = BitmapSource.Create(sw, h, 96 * dpi, 96 * dpi, PixelFormats.Pbgra32, null, dst, rowBytes);
        bmp.Freeze();
        return bmp;
    }

    // Exact signed distance and open-top distance for capsule or notch in device-pixel coordinates.
    private sealed class ShapeGeom
    {
        private readonly bool _notch;
        private readonly double _w, _h, _sh, _depth, _tl, _tr, _bl, _br;
        private readonly (double X, double Y)[] _leftShoulder = [];

        public ShapeGeom(bool notch, double w, double h, double sh, double tl, double tr, double bl, double br)
        {
            _notch = notch && sh > 0;
            _w = w; _h = h;
            _sh = _notch ? Math.Clamp(sh, 0, Math.Min(w / 4, h / 2)) : 0;
            _depth = _sh * (7.0 / 16.0);
            double left = _sh, right = w - _sh;
            double limit = Math.Max(0, Math.Min(_sh > 0 ? Math.Min(h - _depth, h / 2) : h / 2, (right - left) / 2));
            _bl = Math.Clamp(bl, 0, limit);
            _br = Math.Clamp(br, 0, limit);
            _tl = _sh > 0 ? 0 : Math.Clamp(tl, 0, Math.Min(w, h) / 2);
            _tr = _sh > 0 ? 0 : Math.Clamp(tr, 0, Math.Min(w, h) / 2);

            if (_notch)
            {
                // Sample left shoulder C2 cubic pair (mirror of IslandBorder.BuildOutline right shoulder)
                const int N = 12;
                _leftShoulder = new (double, double)[2 * N + 1];
                for (int i = 0; i <= N; i++)
                {
                    double t = i / (double)N;
                    _leftShoulder[i] = Cubic(0, 0, _sh * .28, 0, _sh * .64, 0, _sh * .82, _depth * .18, t);
                }
                for (int i = 1; i <= N; i++)
                {
                    double t = i / (double)N;
                    _leftShoulder[N + i] = Cubic(_sh * .82, _depth * .18, _sh, _depth * .36, _sh, _depth * .72, _sh, _depth, t);
                }
            }
        }

        private static (double X, double Y) Cubic(double x0, double y0, double x1, double y1, double x2, double y2, double x3, double y3, double t)
        {
            double u = 1 - t;
            double b0 = u * u * u, b1 = 3 * u * u * t, b2 = 3 * u * t * t, b3 = t * t * t;
            return (b0 * x0 + b1 * x1 + b2 * x2 + b3 * x3, b0 * y0 + b1 * y1 + b2 * y2 + b3 * y3);
        }

        // Assumes symmetric shape: caller evaluates left half (x <= _w / 2).
        public double SignedDistance(double x, double y)
        {
            if (!_notch)
            {
                double cx = _w * 0.5, cy = _h * 0.5;
                double px = x - cx, py = y - cy;
                double r = px < 0 ? (py < 0 ? _tl : _bl) : (py < 0 ? _tr : _br);
                double qx = Math.Abs(px) - (cx - r);
                double qy = Math.Abs(py) - (cy - r);
                return Math.Sqrt(Math.Max(qx, 0) * Math.Max(qx, 0) + Math.Max(qy, 0) * Math.Max(qy, 0))
                    + Math.Min(Math.Max(qx, qy), 0) - r;
            }
            double open = OpenDistance(x, y);
            if (y < 0)
            {
                // Above top edge: outside
                double dx = x < 0 ? -x : (x > _w ? x - _w : 0);
                return Math.Sqrt(dx * dx + y * y);
            }
            // Inside notch: distance to top edge y=0 vs open boundary
            if (open < 0) return Math.Max(open, -y);
            return open;
        }

        // Signed distance to the boundary excluding top edge y=0 (for notch openTop strokes & edge light).
        // Negative = inside shape, positive = outside shape.
        public double OpenDistance(double x, double y)
        {
            if (!_notch) return SignedDistance(x, y);
            double mx = x <= _w * 0.5 ? x : _w - x;
            bool inside = IsInsideNotchHalf(mx, y);
            double minSq = double.PositiveInfinity;

            // 1) Left shoulder polyline
            for (int i = 0; i < _leftShoulder.Length - 1; i++)
            {
                double d2 = SegDistSq(mx, y, _leftShoulder[i].X, _leftShoulder[i].Y, _leftShoulder[i + 1].X, _leftShoulder[i + 1].Y);
                if (d2 < minSq) minSq = d2;
            }
            // 2) Vertical left wall: x = _sh, y in [_depth, _h - _bl]
            if (_h - _bl > _depth)
            {
                double d2 = SegDistSq(mx, y, _sh, _depth, _sh, _h - _bl);
                if (d2 < minSq) minSq = d2;
            }
            // 3) Bottom-left corner arc: center (_sh + _bl, _h - _bl), radius _bl, third quadrant
            if (_bl > 0)
            {
                double acx = _sh + _bl, acy = _h - _bl;
                double dx = mx - acx, dy = y - acy;
                if (dx <= 0 && dy >= 0)
                {
                    double dist = Math.Abs(Math.Sqrt(dx * dx + dy * dy) - _bl);
                    if (dist * dist < minSq) minSq = dist * dist;
                }
                else
                {
                    double d1 = (mx - _sh) * (mx - _sh) + (y - acy) * (y - acy);
                    double d2 = (mx - acx) * (mx - acx) + (y - _h) * (y - _h);
                    if (d1 < minSq) minSq = d1;
                    if (d2 < minSq) minSq = d2;
                }
            }
            // 4) Bottom straight edge: y = _h, x in [_sh + _bl, _w / 2]
            {
                double d2 = SegDistSq(mx, y, _sh + _bl, _h, _w * 0.5, _h);
                if (d2 < minSq) minSq = d2;
            }

            double d = Math.Sqrt(minSq);
            return inside ? -d : d;
        }

        private bool IsInsideNotchHalf(double mx, double y)
        {
            if (y < 0 || y > _h || mx < 0) return false;
            if (y < _depth)
            {
                // Find shoulder x at y (monotone increasing y along _leftShoulder)
                double sx = _sh;
                for (int i = 0; i < _leftShoulder.Length - 1; i++)
                {
                    var a = _leftShoulder[i];
                    var b = _leftShoulder[i + 1];
                    if (y >= a.Y && y <= b.Y)
                    {
                        double span = b.Y - a.Y;
                        sx = span > 1e-9 ? a.X + (y - a.Y) / span * (b.X - a.X) : b.X;
                        break;
                    }
                }
                return mx >= sx;
            }
            if (mx < _sh) return false;
            if (_bl > 0 && mx < _sh + _bl && y > _h - _bl)
            {
                double dx = (_sh + _bl) - mx, dy = y - (_h - _bl);
                return dx * dx + dy * dy <= _bl * _bl;
            }
            return true;
        }

        private static double SegDistSq(double px, double py, double ax, double ay, double bx, double by)
        {
            double vx = bx - ax, vy = by - ay;
            double wx = px - ax, wy = py - ay;
            double len2 = vx * vx + vy * vy;
            double t = len2 > 1e-12 ? Math.Clamp((wx * vx + wy * vy) / len2, 0, 1) : 0;
            double dx = wx - t * vx, dy = wy - t * vy;
            return dx * dx + dy * dy;
        }
    }

    private static void BoxBlur3(byte[] alpha, int w, int h, int r)
    {
        var tmp = new byte[w * h];
        for (int pass = 0; pass < 3; pass++)
        {
            BlurH(alpha, tmp, w, h, r);
            BlurV(tmp, alpha, w, h, r);
        }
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

    private static uint PackArgb(byte a, byte r, byte g, byte b) => ((uint)a << 24) | ((uint)r << 16) | ((uint)g << 8) | b;

    private static Color ScaleAlpha(Color c, double factor)
        => Color.FromArgb((byte)Math.Clamp(Math.Round(c.A * factor), 0, 255), c.R, c.G, c.B);

    private static SolidColorBrush MakeSolid(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static Color CompositeOver(Color bottom, Color top)
    {
        double ta = top.A / 255.0, ba = bottom.A / 255.0;
        double oa = ta + ba * (1 - ta);
        if (oa <= 1e-6) return Colors.Transparent;
        double or = (top.R * ta + bottom.R * ba * (1 - ta)) / oa;
        double og = (top.G * ta + bottom.G * ba * (1 - ta)) / oa;
        double ob = (top.B * ta + bottom.B * ba * (1 - ta)) / oa;
        return Color.FromArgb((byte)Math.Clamp(Math.Round(oa * 255), 0, 255),
            (byte)Math.Clamp(Math.Round(or), 0, 255),
            (byte)Math.Clamp(Math.Round(og), 0, 255),
            (byte)Math.Clamp(Math.Round(ob), 0, 255));
    }

    private static Color SampleLinearGradient(LinearGradientBrush brush, double pos)
    {
        var stops = brush.GradientStops;
        if (stops.Count == 0) return Colors.Transparent;
        GradientStop prev = stops[0], next = stops[^1];
        foreach (var s in stops)
        {
            if (s.Offset <= pos && (s.Offset >= prev.Offset || prev.Offset > pos)) prev = s;
            if (s.Offset >= pos && (s.Offset <= next.Offset || next.Offset < pos)) next = s;
        }
        double span = next.Offset - prev.Offset;
        double t = span > 1e-6 ? Math.Clamp((pos - prev.Offset) / span, 0, 1) : 0;
        byte a = (byte)Math.Clamp(Math.Round((prev.Color.A + (next.Color.A - prev.Color.A) * t) * brush.Opacity), 0, 255);
        byte r = (byte)Math.Clamp(Math.Round(prev.Color.R + (next.Color.R - prev.Color.R) * t), 0, 255);
        byte g = (byte)Math.Clamp(Math.Round(prev.Color.G + (next.Color.G - prev.Color.G) * t), 0, 255);
        byte b = (byte)Math.Clamp(Math.Round(prev.Color.B + (next.Color.B - prev.Color.B) * t), 0, 255);
        return Color.FromArgb(a, r, g, b);
    }
}
