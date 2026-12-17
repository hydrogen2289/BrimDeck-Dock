using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using BrimDeck;

// The letter inside a collapsed quota ring, rendered offscreen at 100 to 200 %: where its ink lands against the ring's centre, drawn
// as it is now (RingLetter) and as it was (a TextBlock centred in the ring). Nothing is shown. Rings are sized in device pixels
// (10 to 20 across, whole, on whole pixels, as the carousel places them). The ink is measured two ways, as the eye does: its box
// (every pixel with a thirty-second of full alpha or more), its seen box (the outermost columns and rows counted as far in as they
// are faint, as RingLetter places it) and its mass (the pixels' alpha-weighted centre), in device pixels against the ring's centre. With a folder given, the enlarged pictures are saved there too.
internal static class RingLetterChecks
{
    private static readonly FontFamily Font = new("Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI");
    private static readonly Brush Ink = Frozen(Color.FromRgb(0xC8, 0xC8, 0xC8));
    private const int Pad = 4;

    private static Brush Frozen(Color color) { var brush = new SolidColorBrush(color); brush.Freeze(); return brush; }

    // A ring cells pixels across with a track of thick pixels, at scale ppd; the letter 7/12 of the ring across, as in the row.
    private static FrameworkElement Ring(int cell, int thick, string letter, double ppd, bool now, bool drawn)
    {
        double size = cell / ppd, thickness = thick / ppd, font = 7.0 / 12 * cell / ppd;
        var ring = new Grid { Width = size, Height = size };
        if (drawn)
        {
            ring.Children.Add(new Ellipse { Stroke = Frozen(Color.FromRgb(0x44, 0x44, 0x44)), StrokeThickness = thickness });
            double radius = size / 2 - thickness / 2, c = size / 2, angle = .65 * Math.PI * 2;
            var figure = new PathFigure { StartPoint = new Point(c, c - radius), IsClosed = false };
            figure.Segments.Add(new ArcSegment(new Point(c - radius * Math.Sin(angle), c - radius * Math.Cos(angle)), new Size(radius, radius), 0, true, SweepDirection.Counterclockwise, true));
            ring.Children.Add(new System.Windows.Shapes.Path { Data = new PathGeometry([figure]), Stroke = Frozen(Color.FromRgb(0xE0, 0x8A, 0x4A)), StrokeThickness = thickness,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round });
        }
        if (letter.Length == 0) return ring;
        if (now) { if (RingLetter.Create(letter, font, size, size - 2 * thickness, ppd, Font, Ink) is { } path) ring.Children.Add(path); }
        else ring.Children.Add(new TextBlock { Text = letter, FontFamily = Font, FontWeight = FontWeights.SemiBold, FontSize = font, Foreground = Ink,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Center });
        return ring;
    }

    // The picture (BGRA, device pixels): the ring Pad pixels in from the corner.
    private static (byte[] Pixels, int Size) Render(int cell, int thick, string letter, double ppd, bool now, bool drawn, bool dark)
    {
        int pixels = cell + 2 * Pad;
        double side = pixels / ppd;
        // No layout rounding: an element outside a window rounds to the system scale, not to the one rendered at; every size here is whole device pixels already.
        var host = new Grid { Width = side, Height = side, UseLayoutRounding = false, Background = dark ? Frozen(Color.FromRgb(0x20, 0x20, 0x20)) : null };
        var ring = Ring(cell, thick, letter, ppd, now, drawn);
        ring.HorizontalAlignment = HorizontalAlignment.Left; ring.VerticalAlignment = VerticalAlignment.Top; ring.Margin = new Thickness(Pad / ppd);
        host.Children.Add(ring);
        host.Measure(new Size(side, side)); host.Arrange(new Rect(0, 0, side, side)); host.UpdateLayout();
        var bitmap = new RenderTargetBitmap(pixels, pixels, 96 * ppd, 96 * ppd, PixelFormats.Pbgra32);
        bitmap.Render(host);
        var data = new byte[pixels * pixels * 4]; bitmap.CopyPixels(data, pixels * 4, 0);
        return (data, pixels);
    }

    // The visible ink's centre and its mass centre against the ring's centre, device pixels (x, y of each); NaN with no ink.
    private static (double SeenX, double SeenY, double MassX, double MassY) Deviation(int cell, int thick, string letter, double ppd)
    {
        var (data, n) = Render(cell, thick, letter, ppd, now: true, drawn: false, dark: false);
        double sum = 0, sx = 0, sy = 0;
        double[] across = new double[n], down = new double[n];
        for (int y = 0; y < n; y++)
            for (int x = 0; x < n; x++)
            {
                int alpha = data[(y * n + x) * 4 + 3];
                sum += alpha; sx += alpha * (x + .5); sy += alpha * (y + .5);
                across[x] = Math.Max(across[x], alpha); down[y] = Math.Max(down[y], alpha);
            }
        if (sum == 0) return (double.NaN, double.NaN, double.NaN, double.NaN);
        static double Seen(double[] line)
        {
            double strongest = line.Max();
            int first = Array.FindIndex(line, value => value / strongest > .05), last = Array.FindLastIndex(line, value => value / strongest > .05);
            return (first + 1 - line[first] / strongest + last + line[last] / strongest) / 2;
        }
        double centre = Pad + cell / 2.0;
        return (Seen(across) - centre, Seen(down) - centre, sx / sum - centre, sy / sum - centre);
    }

    public static void Run(Action<string, bool> check, string? folder = null)
    {
        // The original report concerned the default small ring. A larger scaled ring
        // with a CJK glyph also exercises fractional display scaling.
        var small = Deviation(12, 2, "A", 1);
        var scaled = Deviation(16, 3, "文", 1.5);
        check("The letter is centered in the default ring",
            Math.Abs(small.SeenX) <= .25 && Math.Abs(small.SeenY) <= .25
            && Math.Abs(small.MassX) <= .4 && Math.Abs(small.MassY) <= .4);
        check("A CJK letter stays centered on a scaled display",
            Math.Abs(scaled.SeenX) <= .25 && Math.Abs(scaled.SeenY) <= .25
            && Math.Abs(scaled.MassX) <= .7 && Math.Abs(scaled.MassY) <= .7);
        if (folder is null) return;

        Directory.CreateDirectory(folder);
        // 100 % and 150 %, before (left) and now (right), the ring 12 px across, enlarged 14 times; the pink lines are the ring's centre.
        const int Zoom = 14, Gap = 12;
        var cellsDrawn = new List<(byte[] Pixels, int Size)>();
        foreach (double ppd in new[] { 1.0, 1.5 })
            foreach (string letter in new[] { "A", "C" })
                foreach (bool now in new[] { false, true })
                    cellsDrawn.Add(Render(12, 2, letter, ppd, now, drawn: true, dark: true));
        int rows = 4, columns = 2, edge = cellsDrawn[0].Size * Zoom;
        int width = columns * edge + (columns + 1) * Gap, height = rows * edge + (rows + 1) * Gap;
        var sheet = new byte[width * height * 4];
        for (int i = 0; i < sheet.Length; i += 4) { sheet[i] = 0x10; sheet[i + 1] = 0x10; sheet[i + 2] = 0x10; sheet[i + 3] = 0xFF; }
        for (int n = 0; n < cellsDrawn.Count; n++)
        {
            var (p, size) = cellsDrawn[n];
            int left = Gap + (n % columns) * (edge + Gap), top = Gap + (n / columns) * (edge + Gap);
            double centre = (Pad + 6.0) * Zoom;
            for (int y = 0; y < size * Zoom; y++)
                for (int x = 0; x < size * Zoom; x++)
                {
                    int src = ((y / Zoom) * size + x / Zoom) * 4, dst = ((top + y) * width + left + x) * 4;
                    Array.Copy(p, src, sheet, dst, 4);
                    if (Math.Abs(y + .5 - centre) < 1 || Math.Abs(x + .5 - centre) < 1) { sheet[dst] = 0xFF; sheet[dst + 1] = 0x40; sheet[dst + 2] = 0xFF; }
                }
        }
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(width, height, 96, 96, PixelFormats.Pbgra32, null, sheet, width * 4)));
        using var file = File.Create(System.IO.Path.Combine(folder, "ring-letter-compare.png"));
        encoder.Save(file);
    }
}
