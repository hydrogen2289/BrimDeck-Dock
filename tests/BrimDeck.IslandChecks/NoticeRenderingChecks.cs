using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BrimDeck;
using BrimDeck.Core.Notices;

internal static class NoticeRenderingChecks
{
    // Reuse the retained slice brushes through a fade, hide and replay. This window
    // has no live notification or clipboard source.
    internal static void CheckBackdrop(IslandNotice window, MainWindow deck, BrimDeck.Core.CollapsedShape shape)
    {
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        void Set(string field, object value) => typeof(IslandNotice).GetField(field, flags)!.SetValue(window, value);
        var layer = (FrameworkElement)typeof(IslandNotice).GetField("_reboundBackdrop", flags)!.GetValue(window)!;
        deck.IslandShadow = new CompactShadowView();
        Set("_shape", shape);
        Set("_restIsland", new Rect(40, 24, 520, 32));
        Set("_cx", 300d);
        Set("_drawnWidth", 520d);
        Set("_k", 1d);
        Set("_sliceDpi", 1d);
        typeof(IslandNotice).GetMethod("DressReboundVisuals", flags)!.Invoke(window, null);
        layer.Visibility = Visibility.Visible;
        layer.Width = 600;
        layer.Height = 80;
        layer.Measure(new Size(600, 80));
        layer.Arrange(new Rect(0, 0, 600, 80));
        var target = new RenderTargetBitmap(600, 80, 96, 96, PixelFormats.Pbgra32);
        uint[] Draw(double opacity)
        {
            window.SetGlowForSnapshot(opacity);
            target.Clear();
            target.Render(layer);
            var pixels = new uint[600 * 80];
            target.CopyPixels(pixels, 600 * 4, 0);
            return pixels;
        }
        var rest = Draw(0);
        var half = Draw(.5);
        var full = Draw(1);
        if (rest.SequenceEqual(half) || half.SequenceEqual(full) || !rest.SequenceEqual(Draw(0)) || !half.SequenceEqual(Draw(.5)))
            throw new InvalidOperationException("A notice backdrop lost its fade or retained stale light on replay.");
        Console.WriteLine("PASS: retained backdrop fades and replays without residual light");
    }

    public static void Run()
    {
        bool near = false;
        int entries = 0;
        foreach (int distance in new[] { 400, 240, 200, 0, 0, 241, 239, 280, 239 })
        {
            bool next = MainWindow.NearRow(near, distance * distance);
            if (!near && next) entries++;
            near = next;
        }
        if (entries != 2) throw new InvalidOperationException("Repeated prefetch without a new pointer approach.");
        var fade = new System.Windows.Media.Animation.DoubleAnimation();
        IslandNotice.LimitFrames(fade);
        int? fps = System.Windows.Media.Animation.Timeline.GetDesiredFrameRate(fade);
        if (fps != (Motion.FrameRate > 120 ? 120 : (int?)null))
            throw new InvalidOperationException($"Unexpected notice clock rate {fps} on {Motion.FrameRate} Hz");

        double due = 0;
        for (int i = 0; i < 1200; i++) due = NoticeFrameClock.Next(due, due + .0005);
        if (Math.Abs(due - 10) > 1e-6 || NoticeFrameClock.Next(due, 11) <= 11)
            throw new InvalidOperationException("Frame deadlines drifted or queued a catch-up frame.");

        var shadow = new CompactShadowView();
        var first = shadow.TryGetReboundSlice(32, 1, out _, out _);
        if (first is null || !ReferenceEquals(first, shadow.TryGetReboundSlice(32, 1, out _, out _))
            || ReferenceEquals(first, shadow.TryGetReboundSlice(32, 1.25, out _, out _)))
            throw new InvalidOperationException("The rebound must reuse shadow images only at the same DPI.");

        foreach (var form in new[] { IslandForm.Notch, IslandForm.Capsule })
            foreach (var dpi in new[] { 1, 1.25, 1.5, 2 })
                CheckOverlay(form, dpi);
        Console.WriteLine("PASS: notification frame pacing, shadow reuse and liquid frames at four display scales");
    }

    private static void CheckOverlay(IslandForm form, double dpi)
    {
        var model = new IslandLiquid(form, 520, 32);
        var overlay = new IslandNotice.LiquidOverlay(new(model, dpi, 1, 16, Colors.Black, Colors.White, .1, 1, Colors.Orange));
        var heights = new double[model.OutlinePoints.Length];
        var beads = new List<IslandLiquid.Circle>();
        var group = new DrawingGroup();
        using (var dc = group.Open()) overlay.Draw(dc, new Rect(0, 0, 520, 32));
        var bitmap = (BitmapSource)((ImageDrawing)group.Children.Single()).ImageSource;
        var pixels = new uint[bitmap.PixelWidth * bitmap.PixelHeight];
        void Draw(double t)
        {
            model.EdgeOuts(t, heights);
            model.Beads(t, beads);
            overlay.Paint(heights, IslandLiquid.GlowAt(t), beads);
            bitmap.CopyPixels(pixels, bitmap.PixelWidth * 4, 0);
        }
        Draw(.42);
        if (!pixels.Any(pixel => (pixel >> 24) == 255) || !pixels.Any(pixel => (pixel & 0xff0000) > 0x500000))
            throw new InvalidOperationException($"Missing ripple or light on {form} at {dpi}");
        uint[] lit = (uint[])pixels.Clone();
        Draw(.96);
        if (pixels.SequenceEqual(lit) || pixels.All(pixel => pixel == 0))
            throw new InvalidOperationException("Ripples should continue after the flash.");
        Draw(model.Total + 1);
        if (pixels.Any(pixel => pixel != 0)) throw new InvalidOperationException("Liquid left a stale frame.");
        Draw(.42);
        if (!pixels.SequenceEqual(lit)) throw new InvalidOperationException("The replay depends on earlier frames.");
    }
}
