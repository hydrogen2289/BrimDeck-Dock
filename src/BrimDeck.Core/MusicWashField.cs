namespace BrimDeck.Core;

// The blurred-cover backdrop (MainWindow.MusicWash) shows the cover's colours, not the picture. The centre square of the cover
// is averaged into Grid by Grid cells, and the app spreads those cells into a smooth field (MusicVisuals.CoverField), so no shape
// of the picture shows. The field is made once per cover, does not depend on the panel's size, and costs only a small bitmap to
// draw, also in the theme fade's software snapshot.
// It replaces a live BlurEffect on the cover scaled up to the panel. That blur was computed at the panel's full size: on the GPU it
// took panel-sized surfaces for each layer, and in software (the theme fade's snapshot) it took seconds, even while hidden.
public static class MusicWashField
{
    public const int Grid = 4;

    // The average colour of each cell of the centre square of a Bgra32 picture, row by row, as B, G, R, A bytes. Colours are
    // weighted by alpha, so transparent pixels do not darken a cell.
    public static byte[] Cells(ReadOnlySpan<byte> pixels, int width, int height, int stride, int grid = Grid)
    {
        var cells = new byte[Math.Max(0, grid) * Math.Max(0, grid) * 4];
        int side = Math.Min(width, height);
        if (side <= 0 || grid <= 0) return cells;
        int left = (width - side) / 2, top = (height - side) / 2;
        for (int cy = 0; cy < grid; cy++)
            for (int cx = 0; cx < grid; cx++)
            {
                int x0 = left + cx * side / grid, x1 = Math.Max(x0 + 1, left + (cx + 1) * side / grid);
                int y0 = top + cy * side / grid, y1 = Math.Max(y0 + 1, top + (cy + 1) * side / grid);
                long b = 0, g = 0, r = 0, a = 0, n = 0;
                for (int y = y0; y < y1; y++)
                    for (int x = x0; x < x1; x++)
                    {
                        int i = y * stride + x * 4;
                        long alpha = pixels[i + 3];
                        b += pixels[i] * alpha; g += pixels[i + 1] * alpha; r += pixels[i + 2] * alpha; a += alpha; n++;
                    }
                int o = (cy * grid + cx) * 4;
                if (a > 0)
                {
                    cells[o] = (byte)((b + a / 2) / a);
                    cells[o + 1] = (byte)((g + a / 2) / a);
                    cells[o + 2] = (byte)((r + a / 2) / a);
                }
                cells[o + 3] = (byte)((a + n / 2) / n);
            }
        return cells;
    }

    // The cells with one more cell on every side that repeats the edge, so blurring them spreads the edge colours instead of
    // fading the field's edges into transparency.
    public static byte[] Padded(ReadOnlySpan<byte> cells, int grid = Grid)
    {
        int padded = grid + 2;
        var ring = new byte[padded * padded * 4];
        if (grid <= 0) return ring;
        for (int y = 0; y < padded; y++)
            for (int x = 0; x < padded; x++)
            {
                int sx = Math.Clamp(x - 1, 0, grid - 1), sy = Math.Clamp(y - 1, 0, grid - 1);
                cells.Slice((sy * grid + sx) * 4, 4).CopyTo(ring.AsSpan((y * padded + x) * 4, 4));
            }
        return ring;
    }
}
