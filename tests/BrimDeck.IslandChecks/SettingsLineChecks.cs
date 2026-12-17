using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using BrimDeck;

// dotnet run -c Release --project tests/BrimDeck.IslandChecks -- settings-lines
// Read the rendered pixels on either side of the gap, independently of the layout's font metrics.
internal static class SettingsLineChecks
{
    public static int Run()
    {
        int failures = 0;
        foreach (bool dark in new[] { false, true })
        foreach (double dpi in new[] { 1d, 1.25, 1.5, 1.75, 2 })
        {
            var palette = new SettingsPalette(dark);
            var dot = new Ellipse { Width = 7, Height = 7, Fill = UI.Brush(palette.Positive) };
            var text = UI.Line("", 12.5, palette.Secondary);
            text.FontFamily = UI.PanelFont;
            var root = new Border { Background = UI.Brush(palette.Surface), UseLayoutRounding = true, SnapsToDevicePixels = true,
                Child = new MarkedLine(dot, text, 6), Width = 160, Height = 30 };
            VisualTreeHelper.SetRootDpi(root, new DpiScale(dpi, dpi));
            foreach (string word in new[] { "已安装", "已启用", "未安装", "正在卸载…", "Installed", "On" })
            {
                text.Text = word;
                root.Measure(new Size(160, 30));
                root.Arrange(new Rect(root.DesiredSize));
                root.UpdateLayout();
                Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ApplicationIdle, () => { });
                int width = (int)Math.Round(root.ActualWidth * dpi), height = (int)Math.Round(root.ActualHeight * dpi);
                var image = new RenderTargetBitmap(width, height, 96 * dpi, 96 * dpi, PixelFormats.Pbgra32);
                image.Render(root);
                var bytes = new byte[width * height * 4];
                image.CopyPixels(bytes, width * 4, 0);
                int gap = (int)Math.Round(10 * dpi);
                double mark = Middle(0, gap), letters = Middle(gap, width);
                if (Math.Abs(mark - letters) <= .55 && Math.Abs(mark - height / 2d) <= .6) continue;
                Console.Error.WriteLine($"{word} {dpi:P0} dark={dark}: mark {mark:F2}, text {letters:F2}, row {height / 2d:F2}");
                failures++;

                // Weight the antialiased edges by the strongest pixel in each row.
                double Middle(int left, int right)
                {
                    double Light(int i) => .2126 * bytes[i + 2] + .7152 * bytes[i + 1] + .0722 * bytes[i];
                    var rows = new double[height];
                    for (int y = 0; y < height; y++)
                        for (int x = left; x < right; x++)
                            rows[y] = Math.Max(rows[y], Math.Abs(Light((y * width + x) * 4) - Light(0)));
                    double peak = rows.Max();
                    if (peak == 0) return double.NaN;
                    int first = Array.FindIndex(rows, v => v > .08 * peak), last = Array.FindLastIndex(rows, v => v > .08 * peak);
                    return (first + 1 - rows[first] / peak + last + rows[last] / peak) / 2;
                }
            }
        }
        Console.WriteLine($"Settings status lines: {failures} failures");
        return failures == 0 ? 0 : 1;
    }
}
