using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BrimDeck.Core.Notices;

namespace BrimDeck;

internal sealed partial class IslandNotice
{
    // A single moving overlay on the retained background. At rest the same outline,
    // normals and lighting profile are shared by every frame of the next notification.
    private LiquidOverlay? _overlay;
    private bool _drawingOverlay;

    private bool PaintOverlay(double glow)
    {
        if (_liquid is not { Liquid: true } model || _part is not null || Form == IslandForm.Line) return false;
        // Keep WPF's brush mapping for translucent, patterned and gradient materials.
        if (SeeThrough || _look.Gradient is not null || _look.Pattern is not null || Rim is not SolidColorBrush rim) return false;
        var key = new OverlayKey(model, SliceDpi, _k, _shape.Shoulder, _look.Surface, rim.Color, rim.Opacity, _look.RimWidth, EdgeLight().Color);
        if (_overlay?.Key != key)
        {
            _overlay = new LiquidOverlay(key);
            _drawingOverlay = false;
        }
        if (_outs.Length < model.OutlinePoints.Length) _outs = new double[model.OutlinePoints.Length];
        model.EdgeOuts(_t, _outs);
        model.Beads(_t, _circles);
        _overlay.Paint(_outs, glow * EdgeLight().Strength, _circles);
        if (!_drawingOverlay)
        {
            _drawingOverlay = true;
            _parts.DrawNow();
        }
        return true;
    }

    internal readonly record struct OverlayKey(IslandLiquid Model, double Dpi, double Scale, double Shoulder,
        Color Fill, Color Rim, double RimOpacity, double RimWidth, Color Light);

    internal sealed class LiquidOverlay
    {
        public readonly OverlayKey Key;
        private readonly WriteableBitmap _image;
        private readonly int _width, _pad;
        private readonly double _unit;
        private readonly List<Strip> _strips;
        private readonly byte[] _light;
        private readonly uint[] _lightPixels = new uint[256];
        private const int Subpixels = 32, Shades = 32;
        private readonly int _levels;

        // A run from outside to inside, in physical pixels. On both long straight
        // edges every pixel in a column follows the same point on the outline.
        // At the curved ends a run holds a single pixel between two normals.
        private readonly record struct Strip(int Pixel, int Step, int Count, int Index, float Mix, float Depth, int Light);

        public LiquidOverlay(OverlayKey key)
        {
            Key = key;
            for (int i = 0; i < _lightPixels.Length; i++) _lightPixels[i] = Pixel(key.Light, i);
            _unit = key.Scale * key.Dpi;
            _pad = (int)Math.Ceiling(IslandLiquid.Band * _unit) + 1;
            _width = (int)Math.Round(key.Model.Width * _unit) + 2 * _pad;
            int height = (int)Math.Round(key.Model.Height * _unit) + 2 * _pad;
            _image = new WriteableBitmap(_width, height, 96 * key.Dpi, 96 * key.Dpi, PixelFormats.Pbgra32, null);
            _strips = new List<Strip>(2 * _width + height * height);
            _levels = (int)Math.Ceiling(((EdgeInset + EdgeSteps[0].Depth) * _unit + 1) * Subpixels);
            _light = new byte[(Shades + 1) * _levels];
            // Composite the same nine bands once, including fractional pixel coverage
            // on both edges. The horizontal fade changes how the bands overlap.
            for (int s = 1; s <= Shades; s++)
                for (int d = 0; d < _levels; d++)
                {
                    double depth = (double)d / Subpixels - EdgeInset * _unit;
                    double alpha = 0;
                    foreach (var band in EdgeSteps)
                    {
                        double coverage = Math.Clamp(Math.Min(depth + .5, band.Depth * _unit - depth + .5), 0, 1);
                        alpha += (1 - alpha) * band.Alpha * s / Shades * coverage;
                    }
                    _light[s * _levels + d] = (byte)Math.Round(alpha * 255);
                }
            MapOutline(height);
        }

        private void MapOutline(int height)
        {
            var points = Key.Model.OutlinePoints;
            bool notch = Key.Model.Form == IslandForm.Notch;
            double width = Key.Model.Width * _unit;
            double shoulder = notch ? Key.Shoulder * Key.Dpi * 7 / 16 : 0;
            int Shade(int x, int y)
            {
                double u = (x + .5 - _pad) / width;
                u = Math.Clamp(Math.Min(u, 1 - u), 0, .5);
                double a = notch ? .06 : .12, b = notch ? .28 : .32, mid = notch ? .72 : .78;
                double fade = u < a ? .6 + (mid - .6) * u / a : mid + (1 - mid) * Math.Min(1, (u - a) / (b - a));
                if (notch) fade *= Math.Clamp((y + .5 - _pad - _unit) / Math.Max(_unit, shoulder - _unit), 0, 1);
                return (int)Math.Round(fade * Shades) * _levels;
            }
            double inside = Math.Max(_levels / (double)Subpixels, Key.RimWidth * Key.Dpi + 1);
            for (int i = 0; i + 1 < points.Length; i++)
            {
                var a = points[i]; var b = points[i + 1];
                double ax = a.X * _unit + _pad, ay = a.Y * _unit + _pad;
                double bx = b.X * _unit + _pad, by = b.Y * _unit + _pad;
                if (Math.Abs(a.Nx) < 1e-9 && Math.Abs(b.Nx) < 1e-9 && a.Ny == b.Ny && ax != bx)
                {
                    int y = a.Ny < 0 ? 0 : height - 1;
                    int count = Math.Min(height / 2, _pad + (int)Math.Ceiling(inside));
                    for (int x = (int)Math.Ceiling(Math.Min(ax, bx) - .5); x + .5 < Math.Max(ax, bx); x++)
                        _strips.Add(new(y * _width + x, y == 0 ? _width : -_width, count, i,
                            (float)((x + .5 - ax) / (bx - ax)), .5f - _pad, Shade(x, height - 1)));
                    continue;
                }

                // Project the pixel centre between the two outward normals of this
                // segment. Distance along the normal is independent of ripple height.
                int reach = (int)Math.Ceiling(Math.Max(inside, _pad));
                int x0 = Math.Max(0, (int)Math.Min(ax, bx) - reach), x1 = Math.Min(_width - 1, (int)Math.Max(ax, bx) + reach);
                int y0 = Math.Max(0, (int)Math.Min(ay, by) - reach), y1 = Math.Min(height - 1, (int)Math.Max(ay, by) + reach);
                for (int y = y0; y <= y1; y++)
                    for (int x = x0; x <= x1; x++)
                    {
                        double dx = x + .5 - ax, dy = y + .5 - ay;
                        double from = dy * a.Nx - dx * a.Ny, to = (x + .5 - bx) * b.Ny - (y + .5 - by) * b.Nx;
                        if (from < 0 || to <= 0) continue;
                        double mix = from / (from + to);
                        double atA = dx * a.Nx + dy * a.Ny;
                        double atB = (x + .5 - bx) * b.Nx + (y + .5 - by) * b.Ny;
                        double depth = -(atA + mix * (atB - atA));
                        if (depth < -_pad || depth > inside) continue;
                        _strips.Add(new(y * _width + x, 0, 1, i, (float)mix, (float)depth, Shade(x, y)));
                    }
            }
        }

        public void Draw(DrawingContext dc, Rect island)
        {
            double dpi = Key.Dpi;
            dc.DrawImage(_image, new Rect(island.X - _pad / dpi, island.Y - _pad / dpi, _width / dpi, _image.PixelHeight / dpi));
        }

        private static uint Pixel(Color color, int a) => (uint)(a << 24 | (color.R * a + 127) / 255 << 16
            | (color.G * a + 127) / 255 << 8 | (color.B * a + 127) / 255);

        // Write into the WPF back buffer directly. A managed copy would also pin
        // a full-width large object for each monitor during every upload.
        public unsafe void Paint(double[] heights, double glow, List<IslandLiquid.Circle> beads)
        {
            _image.Lock();
            try
            {
                int height = _image.PixelHeight;
                var pixels = new Span<uint>(_image.BackBuffer.ToPointer(), _width * height);
                pixels.Clear();
                PaintStrips(pixels, heights, glow);
                foreach (var bead in beads) PaintBead(pixels, height, bead);
                _image.AddDirtyRect(new Int32Rect(0, 0, _width, height));
            }
            finally { _image.Unlock(); }
        }

        private void PaintBead(Span<uint> pixels, int height, IslandLiquid.Circle bead)
        {
            double cx = _pad + bead.X * _unit - .5, cy = _pad + bead.Y * _unit - .5, r = bead.R * _unit;
            int right = Math.Min(_width - 1, (int)(cx + r + .5));
            int bottom = Math.Min(height - 1, (int)(cy + r + .5));
            for (int y = Math.Max(0, (int)(cy - r - .5)); y <= bottom; y++)
                for (int x = Math.Max(0, (int)(cx - r - .5)); x <= right; x++)
                {
                    double dx = x - cx, dy = y - cy;
                    int a = (int)(Math.Clamp(r + .5 - Math.Sqrt(dx * dx + dy * dy), 0, 1) * 255 + .5);
                    int p = y * _width + x;
                    pixels[p] = Blend(pixels[p], Key.Fill, a);
                }
        }

        private void PaintStrips(Span<uint> pixels, double[] heights, double glow)
        {
            double rim = Key.RimWidth * Key.Dpi, rimAlpha = Key.Rim.A * Key.RimOpacity;
            uint fill = Pixel(Key.Fill, 255);
            double solidDepth = Math.Max(Key.Dpi, rim + .5);
            foreach (ref readonly var strip in System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_strips))
            {
                int i = strip.Index;
                double h = heights[i] + (heights[i + 1] - heights[i]) * strip.Mix;
                bool swell = h > .04;
                if (!swell && glow <= 0) continue;
                double offset = h * _unit;
                int start = Math.Max(0, (int)(-strip.Depth - offset - .5));
                int p = strip.Pixel + start * strip.Step;
                for (int j = start; j < strip.Count; j++, p += strip.Step)
                {
                    double d = strip.Depth + j + offset;
                    if (d < -.5) continue;
                    bool solid = swell && strip.Depth + j < solidDepth;
                    if (!solid && glow <= 0) break;
                    int index = (int)(d * Subpixels + .5);
                    int light = glow > 0 && (uint)index < _levels ? (int)(_light[strip.Light + index] * glow + .5) : 0;
                    if (!solid) { if (light > 0) pixels[p] = _lightPixels[light]; continue; }
                    int alpha = (int)(Math.Min(1, d + .5) * 255 + .5);
                    int border = rim > 0 ? (int)(Math.Clamp(rim - d + .5, 0, 1) * rimAlpha + .5) : 0;
                    if (border + light == 0 && alpha == 255) { pixels[p] = fill; continue; }
                    pixels[p] = Blend(Blend(Pixel(Key.Fill, alpha), Key.Rim, border * alpha / 255), Key.Light, light);
                }
            }
        }

        private static uint Blend(uint under, Color over, int alpha)
        {
            if (alpha == 0) return under;
            if (alpha == 255) return Pixel(over, alpha);
            // Scale two channels at a time, keeping each product in 16 bits.
            uint m = (uint)(256 - alpha);
            uint rb = ((under & 0xff00ff) * m >> 8) & 0xff00ff;
            uint ag = ((under >> 8) & 0xff00ff) * m & 0xff00ff00;
            return Pixel(over, alpha) + (ag | rb);
        }
    }
}
