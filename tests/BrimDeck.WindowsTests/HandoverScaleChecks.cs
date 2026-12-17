using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using BrimDeck;

// Regression (6b207b8a): PageHandover.Snapshot captures at monitor * panel scale pixels while keeping DIP size.
internal static class HandoverScaleChecks
{
    public static void Run(Action<string, bool> check)
    {
        const double width = 120, height = 40;
        bool ok = true;
        foreach (var (monitor, panel) in new[] { (1.25, 1.5), (1.5, 1.25) })
        {
            var page = new Border { Width = width, Height = height, Background = Brushes.White };
            var host = new Grid();
            host.Children.Add(page);
            UI.Scale(host, panel);
            host.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            host.Arrange(new Rect(host.DesiredSize));
            var picture = PageHandover.Snapshot(page, width, height, new DpiScale(monitor, monitor));
            int across = (int)Math.Ceiling(width * monitor * panel), down = (int)Math.Ceiling(height * monitor * panel);
            ok &= picture.PixelWidth == across && picture.PixelHeight == down
                && Math.Abs(picture.Width - width) < 1e-3 && Math.Abs(picture.Height - height) < 1e-3;
        }
        check("handover snapshot matches monitor*panel pixel dimensions while preserving DIP size", ok);
    }
}
