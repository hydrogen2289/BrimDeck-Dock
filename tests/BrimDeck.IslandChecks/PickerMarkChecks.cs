using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BrimDeck;
using BrimDeck.Core;

// dotnet run -c Release --project tests/BrimDeck.IslandChecks -- picker
// The group strip shares a fractional width among its buttons. Test the actual retained
// drawing against the background, including paths whose ink is off the 24-unit grid centre.
internal static class PickerMarkChecks
{
    public static int Run()
    {
        int count = 0;
        double worst = 0, clock = 0;
        foreach (double pixels in new[] { 1, 1.25, 1.5, 1.75, 2 })
        foreach (var page in new[] { PickerPage.Emoji, PickerPage.Symbols })
        {
            IEnumerable<string> ids = page == PickerPage.Emoji
                ? PickerCatalog.EmojiGroups.Select(g => g.Id).Append(PickerCatalog.KaomojiGroup)
                : PickerCatalog.SymbolGroups.Select(g => g.Id);
            foreach (string id in ids.Prepend(PickerSheet.RecentId))
            foreach (var (width, height) in new[] { (24d, 24d), (196.0 / 7, 26d), (299.0 / 11, 28d) })
            {
                var mark = MainWindow.PickerNavMark(page, id, PanelTheme.Main.ColorOf("textPrimary"), pixels);
                var button = new Border { Child = mark, Background = UI.Brush(PanelTheme.Main.FillSelected), UseLayoutRounding = false };
                var size = new Size(width, height);
                button.Measure(size);
                button.Arrange(new Rect(size));
                button.UpdateLayout();
                var ink = mark.TransformToAncestor(button).TransformBounds(VisualTreeHelper.GetContentBounds(mark));
                var box = VisualTreeHelper.GetContentBounds(button);
                double offset = Math.Max(Math.Abs(ink.Left + ink.Right - box.Left - box.Right),
                    Math.Abs(ink.Top + ink.Bottom - box.Top - box.Bottom)) * pixels / 2;
                if (ink.IsEmpty || box.IsEmpty || !box.Contains(ink) || !(offset <= .01))
                {
                    Console.Error.WriteLine($"FAIL: {page} {id} at {pixels}x: ink {ink}, button {box}, offset {offset} px");
                    return 1;
                }
                if (id == PickerSheet.RecentId) clock = Math.Max(clock, ClockOffset(button, pixels));
                count++;
                worst = Math.Max(worst, offset);
            }
        }
        if (clock > .5)
        {
            Console.Error.WriteLine($"FAIL: the recent clock is off by {clock} px after rasterization");
            return 1;
        }
        Console.WriteLine($"PASS: {count} picker marks, maximum centre offset {worst:0.####} px, clock after rasterization {clock:0.####} px");
        return 0;
    }

    // The outer edge of the clock is circular. Half coverage separates the ring from the
    // translucent selected background, with at most half a pixel of raster rounding.
    private static double ClockOffset(Border button, double scale)
    {
        const int side = 64;
        var bitmap = new RenderTargetBitmap(side, side, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bitmap.Render(button);
        var data = new byte[side * side * 4];
        bitmap.CopyPixels(data, side * 4, 0);
        var ring = Rect.Empty;
        for (int y = 0; y < side; y++)
            for (int x = 0; x < side; x++)
                if (data[(y * side + x) * 4 + 3] >= 128) ring.Union(new Rect(x, y, 1, 1));
        if (ring.IsEmpty) return double.PositiveInfinity;
        return Math.Max(Math.Abs(ring.Left + ring.Right - button.ActualWidth * scale),
            Math.Abs(ring.Top + ring.Bottom - button.ActualHeight * scale)) / 2;
    }
}
