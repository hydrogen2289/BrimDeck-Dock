using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using BrimDeck;
using BrimDeck.Native;

// A text drawn by DirectWrite (CompactRaster) is rasterized at its device-pixel phase. When an ancestor moves it without laying it
// out again, WPF does not redraw it; TextPlacement notices the move after the layout pass and asks for a redraw. One listener per
// dispatcher now does this for every text (it was one per text, and every layout pass walked them all), so check that a text still
// follows a fractional move, ignores a whole-pixel one, is left alone while hidden and is redrawn once shown at a new phase.
//   dotnet run -c Release --project tests/BrimDeck.IslandChecks -- placement
internal static class TextPlacementChecks
{
    private sealed class Probe : FrameworkElement
    {
        internal int Renders;
        protected override void OnRender(DrawingContext dc)
        {
            Renders++;
            CompactRaster.Grid(this, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        }
    }

    public static int Run()
    {
        var probe = new Probe { Width = 40, Height = 20, HorizontalAlignment = HorizontalAlignment.Left };
        var mover = new Border { Margin = new Thickness(10, 10, 0, 0), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Child = probe };
        var window = new Window
        {
            Width = 200, Height = 100, Content = new Grid { Children = { mover } }, ShowInTaskbar = false, ShowActivated = false,
            WindowStyle = WindowStyle.None, AllowsTransparency = true, ResizeMode = ResizeMode.NoResize, Left = -20000, Top = -20000,
        };
        int failures = 0;
        void Check(string what, bool ok)
        {
            Console.WriteLine((ok ? "PASS: " : "FAIL: ") + what);
            if (!ok) failures++;
        }
        try
        {
            window.Show();
            Settle();
            double dpi = VisualTreeHelper.GetDpi(probe).PixelsPerDip;
            int renders = probe.Renders;
            Check("the probe text is drawn once shown", renders > 0);

            // Half a device pixel to the right: the text's phase changes, so it must be drawn again.
            mover.Margin = new Thickness(10 + .5 / dpi, 10, 0, 0);
            Settle();
            Check("a text moved by half a device pixel by its parent is drawn again", probe.Renders > renders);

            // A whole device pixel further: the same phase, so the bitmap is reused and nothing is drawn.
            renders = probe.Renders;
            mover.Margin = new Thickness(10 + 1.5 / dpi, 10, 0, 0);
            Settle();
            Check("a text moved by a whole device pixel is not drawn again", probe.Renders == renders);

            // Hidden, a move asks for nothing; shown again at a new phase, it is drawn at that phase.
            mover.Visibility = Visibility.Hidden;
            Settle();
            renders = probe.Renders;
            mover.Margin = new Thickness(10 + 2.25 / dpi, 10, 0, 0);
            Settle();
            Check("a hidden text that moves is not drawn", probe.Renders == renders);
            mover.Visibility = Visibility.Visible;
            Settle();
            Check("a hidden text moved to a new phase is drawn again once shown", probe.Renders > renders);

            var shift = new TranslateTransform();
            mover.RenderTransform = shift;
            Settle();
            renders = probe.Renders;
            shift.X = .5 / dpi;
            Settle();
            Check("translation without layout updates the pixel phase", probe.Renders > renders);
            renders = probe.Renders;
            mover.Margin = new Thickness(10 + 3.25 / dpi, 10, 0, 0);
            Settle();
            Check("layout and translation agree on the phase after a whole pixel move", probe.Renders == renders);
            var scale = new ScaleTransform(1.25, 1.25);
            mover.RenderTransform = scale;
            Settle();
            renders = probe.Renders;
            scale.ScaleX = 1.5;
            Settle();
            Check("a replacement scale transform still changes the text grid", probe.Renders > renders);

            CheckHostSize(window, Check);
            CheckBackdrops(window, Check);
            CheckEdges(window, Check);
            CheckGlow(window, Check);
        }
        finally { window.Close(); }
        return failures == 0 ? 0 : 1;
    }

    private static void CheckHostSize(Window window, Action<string, bool> check)
    {
        var source = (HwndSource)PresentationSource.FromVisual(window);
        var dpi = VisualTreeHelper.GetDpi(window);
        double left = window.Left, top = window.Top, width = window.Width, height = window.Height;
        int sizes = 0;
        IntPtr CountSize(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (message == 0x0005) sizes++; // WM_SIZE
            return IntPtr.Zero;
        }
        void Resize(double w, double h)
        {
            sizes = 0;
            bool resized = WindowsHost.TryResizePanel(window, w, h);
            Settle();
            check("a two-axis resize sends one WM_SIZE and preserves the panel origin",
                resized && sizes == 1 && window.Left == left && window.Top == top);
            check("WPF picks up both host dimensions at the window DPI",
                Math.Abs(window.Width - w) * dpi.DpiScaleX <= .501 && Math.Abs(window.Height - h) * dpi.DpiScaleY <= .501);
        }
        source.AddHook(CountSize);
        try { Resize(363, 207); Resize(width, height); }
        finally { source.RemoveHook(CountSize); }
    }

    private static void CheckBackdrops(Window window, Action<string, bool> check)
    {
        var look = PanelTheme.Main;
        var mail = AgendaDraw.Label("邮箱", 12, look.Primary);
        var apps = AgendaDraw.Label("应用", 12, look.Secondary);
        Button Segment(InkCentredText label, bool on) =>
            AgendaDraw.Segment(look, label, label.Text.Text, on, () => { }, _ => { }, 24, new Thickness(8, 0, 8, 0));
        var track = AgendaDraw.Segments(look, [Segment(apps, false), Segment(mail, true)], 1, null, false, fit: true);
        track.HorizontalAlignment = HorizontalAlignment.Right;
        track.VerticalAlignment = VerticalAlignment.Top;
        var glow = new Border { Width = 30, Height = 52, Background = Brushes.Blue, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        var page = new Grid { Children = { glow, new Border { Background = Brushes.Gray, Margin = new Thickness(0, 60, 0, 0) } } };
        var root = new Grid { Background = Brushes.Black, Children = { new Grid { Children = { page } }, track } };
        window.Content = root;
        Settle();
        var selected = TextSurface.Behind(mail.Text);
        check("the chosen and idle labels see distinct solid backgrounds above a two-column page",
            selected.HasValue && TextSurface.Behind(apps.Text) is { } other && selected != other);
        glow.HorizontalAlignment = HorizontalAlignment.Right;
        Settle();
        check("real overlapping artwork still uses grayscale", TextSurface.Behind(mail.Text) == null);
        glow.Visibility = Visibility.Collapsed;
        root.Opacity = .7;
        Settle();
        check("a translucent switch stays grayscale", TextSurface.Behind(mail.Text) == null);

        var list = new ViewportStack { Margin = new Thickness(0, 0, 0, 24) };
        for (int i = 0; i < 6; i++)
        {
            var words = new NoticeRowTexts();
            words.Children.Add(UI.Fixed("排查问题原因", 12.5, NoticeLines.RowTitleLine, look.Primary, FontWeights.SemiBold));
            words.Children.Add(UI.Fixed("刚刚", 11, NoticeLines.RowTitleLine, look.Tertiary));
            words.Children.Add(UI.Fixed("运行中", 12, NoticeLines.RowPreviewLine, look.Secondary));
            list.Children.Add(new Border { Child = words, Padding = new Thickness(7) });
        }
        var scroll = new ScrollViewer { Content = list, Height = 100, VerticalScrollBarVisibility = ScrollBarVisibility.Hidden };
        NoticeFade.Rows(scroll, list, 24);
        window.Content = new Border { Background = Brushes.Black, Child = scroll };
        Settle();
        bool Solid(int index) => ((NoticeRowTexts)((Border)list.Children[index]).Child).Children.Cast<Visual>().All(label => TextSurface.Behind(label) != null);
        check("the bottom fade leaves the title, time and preview above it on a solid background", Solid(0) && !Solid(1));
        scroll.ScrollToVerticalOffset(50);
        Settle();
        check("scrolling a faded row up restores its backdrop", Solid(1) && !Solid(2));
        scroll.ScrollToEnd();
        Settle();
        check("the last row is clear at the end of the list", Solid(5) && list.Children.Cast<UIElement>().All(row => row.OpacityMask == null));
    }

    private static void CheckEdges(Window window, Action<string, bool> check)
    {
        var hover = new Border { Background = Brushes.Blue, Opacity = 0 };
        var label = new BrowserLabel { Text = "小时", FontSize = 11 };
        var button = new Grid { Background = Brushes.Black, Children = { hover, label } };
        window.Content = button;
        Settle();
        check("an invisible hover layer does not obscure the theme color", TextSurface.Behind(label) == Colors.Black);
        hover.Opacity = .5;
        check("a visible overlay still uses grayscale", TextSurface.Behind(label) == null);

        var rows = new StackPanel();
        for (int i = 0; i < 8; i++)
            rows.Children.Add(new BrowserLabel { Text = "19:30", FontSize = 11, Height = 20 });
        var scroll = new ScrollViewer { Content = rows, Height = 100, VerticalScrollBarVisibility = ScrollBarVisibility.Hidden };
        NoticeFade.Foot(scroll, 24);
        window.Content = new Border { Background = Brushes.Black, Child = scroll };
        Settle();
        bool Solid(int row) => TextSurface.Behind(rows.Children[row]) == Colors.Black;
        check("only the rows crossing the viewer fade use grayscale", Solid(0) && Solid(2) && !Solid(3) && !Solid(4));
        scroll.ScrollToVerticalOffset(40);
        Settle();
        check("a scrolled label regains its solid backdrop above the fade", Solid(3) && Solid(4) && !Solid(5));
        scroll.ScrollToEnd();
        Settle();
        check("the final row regains its backdrop when the viewer mask clears", Solid(7));
        scroll.OpacityMask = Brushes.Gray;
        check("an unrecognized mask is never assumed opaque", !Solid(7));

        var columns = new StackPanel { Orientation = Orientation.Horizontal };
        for (int i = 0; i < 6; i++) columns.Children.Add(new BrowserLabel { Text = "文件", Width = 40 });
        var across = new ScrollViewer { Width = 200, Content = columns, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled };
        var mask = new LinearGradientBrush(new GradientStopCollection
        {
            new(Colors.Transparent, 0), new(Colors.Black, .08), new(Colors.Black, .9), new(Colors.Transparent, 1)
        }, new Point(), new Point(1, 0));
        across.OpacityMask = mask;
        window.Content = new Border { Background = Brushes.Black, Child = across };
        Settle();
        bool Clear(int i) => TextSurface.Behind(columns.Children[i]) == Colors.Black;
        check("horizontal fades protect both edges while keeping the middle clear", !Clear(0) && Clear(2) && !Clear(4));
        mask.RelativeTransform = new TranslateTransform(.5, 0);
        check("a transformed gradient is not a plain edge fade", !Clear(2));
    }

    private static void CheckGlow(Window window, Action<string, bool> check)
    {
        var glow = new TextGlow(new Rect(-20, -10, 160, 100), Color.FromArgb(64, 255, 0, 0), [(0, 1), (1, 0)]);
        var label = new BrowserLabel { Text = "今天", FontSize = 15, Margin = new Thickness(10, 10, 0, 0) };
        var root = new Grid { Background = Brushes.Black, Children = { glow, label } };
        window.Content = root;
        Settle();
        var ground = TextSurface.ForLabel(label, null, out var map);
        check("the glow is sampled in label coordinates over the real base", ground == Colors.Black && map != null &&
            map.At(50, 30, Colors.Black).R == 64 && map.At(90, 30, Colors.Black).R == 32 && map.At(140, 30, Colors.Black).R == 0);
        check("a renderer without gradient support still declines the glow", TextSurface.Behind(label) == null);
        root.Opacity = .7;
        check("a transparent window or panel cannot use the glow as an opaque backdrop",
            TextSurface.ForLabel(label, null, out var faded) == null && faded == null);
        root.Opacity = 1;
        root.Children.Insert(1, new Border { Background = Brushes.Blue });
        Settle();
        check("artwork above the glow still prevents LCD compositing", TextSurface.ForLabel(label, null, out var art) == null && art == null);
    }

    private static void Settle()
    {
        for (int i = 0; i < 3; i++) Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ApplicationIdle, () => { });
    }
}
