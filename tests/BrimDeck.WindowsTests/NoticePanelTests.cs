using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using BrimDeck;

// Layout behavior of the notices page's WPF panels (src/BrimDeck/NoticePanels.cs): header wrapping & DPI centering,
// consistent row time placement, optional/wrapping action buttons, FitLineBox caching, and ViewportStack scroll anchoring.
internal static class NoticePanelTests
{
    private static TextBlock Text(string text, double size, bool wrap = false)
        => new() { Text = text, FontSize = size, FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI"), TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis };

    private static Rect Lay(Panel panel, double width, out Size desired)
    {
        panel.Measure(new Size(width, double.PositiveInfinity));
        desired = panel.DesiredSize;
        panel.Arrange(new Rect(0, 0, width, desired.Height));
        return new Rect(0, 0, width, desired.Height);
    }

    private static Rect Box(UIElement element) => new(element.TranslatePoint(new Point(), (UIElement)VisualTreeHelper.GetParent(element)), element.RenderSize);

    // Regression (17a99a68): "未读" button face at 125% DPI snaps whole to device pixels with ink centered.
    private static void UnreadFace(Action<string, bool> check, double scale)
    {
        var text = new TextBlock { Text = "未读", FontSize = 11, FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI") };
        var words = new InkCentredText(text) { VerticalAlignment = VerticalAlignment.Stretch, HorizontalAlignment = HorizontalAlignment.Center };
        var face = new Border { Height = NoticeLines.HeadLine, Padding = new Thickness(8, 0, 8, 0), Child = words };
        words.FitHeight(face, NoticeLines.HeadLine, "未读");
        var tools = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Children = { new Button { Content = face, Template = new ControlTemplate(typeof(Button)) { VisualTree = new FrameworkElementFactory(typeof(ContentPresenter)) } }, new Border { Width = 48, Height = NoticeLines.HeadLine } } };
        var head = new NoticeHead { Children = { Text("通知", 15), Text("今天 8 条", 11.5), tools } };
        var root = new Border { UseLayoutRounding = true, Padding = new Thickness(4, 3, 4, 3), Child = head, Width = 236 };
        void Layout() { root.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity)); root.Arrange(new Rect(root.DesiredSize)); root.UpdateLayout(); }
        Layout();
        VisualTreeHelper.SetRootDpi(root, new DpiScale(scale, scale));
        for (int pass = 0; pass < 3; pass++) Layout();
        var faceBox = face.TransformToAncestor(root).TransformBounds(new Rect(face.RenderSize));
        double textTop = text.TransformToAncestor(root).Transform(new Point()).Y;
        var (inkTop, inkBottom) = InkCentredText.InkSpan(text, scale);
        double off = ((textTop + (inkTop + inkBottom) / 2) - (faceBox.Top + faceBox.Bottom) / 2) * scale;
        bool whole = Math.Abs(faceBox.Top * scale - Math.Round(faceBox.Top * scale)) < .01 && Math.Abs(faceBox.Height * scale - Math.Round(faceBox.Height * scale)) < .01;
        Console.WriteLine($"  (未读 at {scale:0.##}x: face {faceBox.Height * scale:0.##} px, letters {off:0.##} px off its middle)");
        check($"\"未读\" in head at {scale * 100:0}% snaps to device pixels with ink centered",
            VisualTreeHelper.GetDpi(words).PixelsPerDip == scale && whole && face.RenderSize.Height == face.Height && tools.RenderSize.Height >= face.Height && Math.Abs(off) <= .5);
    }

    public static void Run(Action<string, bool> check)
    {
        // ----- Header: wide one-line, narrow wrap, taller tool & DPI centering -----
        NoticeHead Head(string count)
        {
            var head = new NoticeHead();
            var title = Text("通知", 15); title.Height = 20;
            var tools = new Border { Width = 112, Height = 20 };
            var counter = Text(count, 11.5, wrap: true); counter.LineHeight = NoticeLines.CountLine; counter.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
            head.Children.Add(title); head.Children.Add(counter); head.Children.Add(tools);
            return head;
        }
        const string paused = "今天 8 条 · 暂停至 17:46";
        var wide = Head(paused); Lay(wide, 400, out var wideSize);
        var narrow = Head(paused); Lay(narrow, 170, out var narrowSize);
        var (nTitle, nCount, nTools) = (narrow.Children[0], narrow.Children[1], narrow.Children[2]);
        check("NoticeHead lays out one-line when wide and wraps full count below title/tools when narrow",
            wideSize.Height == NoticeLines.HeadLine && wide.Children[1].RenderSize.Width > 0 && Box(wide.Children[1]).Left >= Box(wide.Children[0]).Right
            && Math.Abs(Box(wide.Children[2]).Right - 400) < .5 && Box(wide.Children[1]).Right <= Box(wide.Children[2]).Left
            && narrowSize.Height > NoticeLines.HeadLine && Box(nCount).Top >= NoticeLines.HeadLine && Box(nCount).Left == 0
            && ((TextBlock)nCount).Text.Contains("17:46") && Box(nCount).Width <= 170.5 && Box(nTitle).Right <= Box(nTools).Left
            && Math.Abs(Box(nTools).Right - 170) < .5 && Box(nTools).Top == 0 && nCount.RenderSize.Height <= NoticeLines.CountLine * NoticeLines.CountLines + .5);

        var tall = Head("今天 8 条"); ((Border)tall.Children[2]).Height = 21; Lay(tall, 400, out var tallSize);
        check("NoticeHead grows for a taller tool and keeps title vertically centered",
            tallSize.Height == 21 && Box(tall.Children[2]).Top == 0 && tall.Children[2].RenderSize.Height == 21 && Math.Abs(Box(tall.Children[0]).Top - .5) < .01);
        UnreadFace(check, 1.25);

        // ----- Row texts: wide vs tight time placement and width-only consistency -----
        NoticeRowTexts Row(string title, string time)
        {
            var row = new NoticeRowTexts();
            var t = Text(title, 12.5); t.Height = NoticeLines.RowTitleLine; t.FontWeight = FontWeights.SemiBold;
            var when = Text(time, 11); when.Height = NoticeLines.RowTitleLine;
            var preview = Text("E1-S23 两条训练队列运行中，预计 11-01 早上完成", 12); preview.LineHeight = NoticeLines.RowPreviewLine;
            row.Children.Add(t); row.Children.Add(when); row.Children.Add(preview);
            return row;
        }
        var roomy = Row("Claude Code · ocbench-gen", "15 分钟前"); Lay(roomy, 170, out var roomySize);
        var (rTitle, rTime, rPreview) = (roomy.Children[0], roomy.Children[1], roomy.Children[2]);
        var tight = Row("Claude Code · ocbench-gen", "15 分钟前"); Lay(tight, 120, out var tightSize);
        var (tTitle, tTime, tPreview) = (tight.Children[0], tight.Children[1], tight.Children[2]);
        check("NoticeRowTexts places time beside title when wide and before preview when narrow",
            Math.Abs(Box(rTime).Right - 170) < .5 && Box(rTime).Top == 0 && Box(rTitle).Right <= Box(rTime).Left
            && Box(rPreview).Top >= NoticeLines.RowTitleLine && Box(rPreview).Left == 0 && Math.Abs(Box(rPreview).Width - 170) < .5 && roomySize.Height == 36
            && Math.Abs(Box(tTitle).Width - 120) < .5 && Box(tTime).Top >= NoticeLines.RowTitleLine && Box(tTime).Left == 0 && Box(tPreview).Left >= Box(tTime).Right
            && Box(tPreview).Top >= NoticeLines.RowTitleLine && Box(tPreview).Right <= 120.5 && tightSize.Height == 36);

        bool consistent = true;
        foreach (double width in new[] { 110, 130, 146, 160, 200 })
        {
            var a = Row("短", "1 分钟前"); var b = Row("A very long title that has to be trimmed at the end of the line", "45 minutes ago");
            Lay(a, width, out _); Lay(b, width, out _);
            consistent &= (Box(a.Children[1]).Top == 0) == (Box(b.Children[1]).Top == 0);
        }
        check("NoticeRowTexts places time consistently by width alone regardless of text lengths", consistent);

        // ----- Action buttons: single line, wrapping, MainLast=false, and optional copy button (0877441f) -----
        NoticeButtons Buttons(bool main = true)
        {
            var row = new NoticeButtons { MainLast = main };
            row.Children.Add(new Border { Width = 32, Height = 32 });
            row.Children.Add(new Border { Width = 60, Height = 32 });
            row.Children.Add(new Border { Width = 60, Height = 32 });
            row.Children.Add(new Border { Width = 100, Height = 32 });
            return row;
        }
        var oneLine = Buttons(); Lay(oneLine, 400, out var oneSize);
        var twoLines = Buttons(); Lay(twoLines, 178, out var twoSize);
        var plain = Buttons(main: false); Lay(plain, 400, out _);
        check("NoticeButtons keeps MainLast right-aligned across 1-line and wrapped layouts, and left-packs when MainLast=false",
            oneSize.Height == 32 && Math.Abs(Box(oneLine.Children[3]).Right - 400) < .5 && Box(oneLine.Children[0]).Left == 0 && Box(oneLine.Children[2]).Right <= Box(oneLine.Children[3]).Left
            && twoSize.Height == 32 + NoticeButtons.LineGap + 32 && Box(twoLines.Children[3]).Top == 32 + NoticeButtons.LineGap && Math.Abs(Box(twoLines.Children[3]).Right - 178) < .5
            && Enumerable.Range(0, 4).All(i => Box(twoLines.Children[i]).Right <= 178.5 && Box(twoLines.Children[i]).Left >= 0)
            && Math.Abs(Box(plain.Children[3]).Right - 400) > 1 && Box(plain.Children[3]).Left > Box(plain.Children[2]).Right);

        NoticeButtons Round()
        {
            var row = new NoticeButtons { MainLast = true };
            for (int i = 0; i < 4; i++) row.Children.Add(new Border { Width = 32, Height = 32 });
            var main = new Border { Width = 80, Height = 32 };
            row.Children.Add(main);
            row.Optional = row.Children[1];
            row.CompactMain = compact => main.Width = compact ? 32 : 80;
            return row;
        }
        bool OneLine(NoticeButtons row, double width) => row.DesiredSize.Height == 32 && Math.Abs(Box(row.Children[4]).Right - width) < .5 && Box(row.Children[0]).Left == 0;
        var actions = Round();
        Lay(actions, 180, out _);
        bool hidOptional = OneLine(actions, 180) && actions.Children[1].Visibility == Visibility.Collapsed;
        Lay(actions, 400, out _);
        bool showedOptional = OneLine(actions, 400) && actions.Children[1].Visibility == Visibility.Visible;
        var wrapped = Round(); Lay(wrapped, 140, out var wrappedSize);
        check("NoticeButtons hides optional action when narrow, restores it when wide, and wraps with it shown if still too narrow",
            hidOptional && showedOptional && wrappedSize.Height > 32 && wrapped.Children[1].Visibility == Visibility.Visible
            && Enumerable.Range(0, 5).All(i => Box(wrapped.Children[i]).Right <= 140.5));

        // ----- FitLineBox: caching, trimming, text change re-measure, RTL -----
        var shortLine = new FitLineBox { Child = Text("短标题", 12.5) };
        var longLine = new FitLineBox { Child = Text("A very long title that has to be trimmed at the end of the line", 12.5) };
        var lines = new StackPanel { Children = { shortLine, longLine } };
        Lay(lines, 300, out _);
        var fitted = shortLine.Child.DesiredSize;
        Lay(lines, 200, out _);
        bool fitAndCut = shortLine.Child.DesiredSize == fitted && !shortLine.Cut && Math.Abs(shortLine.Child.RenderSize.Width - shortLine.Natural) < .5
            && longLine.Cut && longLine.Child.RenderSize.Width <= 200.5;
        ((TextBlock)shortLine.Child).Text = "一个长得放不下的标题，一个长得放不下的标题，一个长得放不下的标题";
        Lay(lines, 200, out _);
        check("FitLineBox caches natural width while fitting, trims overflowing text, and remeasures on text change",
            fitAndCut && shortLine.Cut && shortLine.Child.RenderSize.Width <= 200.5);

        var rtl = new FitLineBox { Child = new TextBlock { Text = "שלום", FontSize = 12, FlowDirection = FlowDirection.RightToLeft } };
        Lay(new StackPanel { Children = { rtl } }, 200, out _);
        check("FitLineBox aligns right-to-left fitting text to the right edge",
            Math.Abs(Box(rtl.Child).Right - 200) < .5 || Math.Abs(rtl.Child.TranslatePoint(new Point(), rtl).X - 200) < .5);

        // ----- ViewportStack: lazy viewport layout on width change & scroll -----
        var stack = new ViewportStack();
        var rows = Enumerable.Range(0, 30).Select(i => new Border { Height = 40, Child = Text("行 " + i, 12) }).ToList();
        foreach (var row in rows) stack.Children.Add(row);
        var list = new ScrollViewer { Content = stack, Width = 300, Height = 200, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Hidden };
        var listWindow = new Window { Width = 400, Height = 300, ShowInTaskbar = false, ShowActivated = false, WindowStyle = WindowStyle.None, Left = -20000, Top = -20000, Content = list };
        try
        {
            listWindow.Show(); Pump();
            list.Width = 220; Pump();
            bool visibleOnly = rows[0].RenderSize.Width == 220 && rows[4].RenderSize.Width == 220 && rows[20].RenderSize.Width == 300 && rows[29].RenderSize.Width == 300
                && stack.DesiredSize.Height == 30 * 40 && Box(rows[29]).Top == 29 * 40;
            list.ScrollToEnd(); Pump();
            check("ViewportStack lays out only visible rows on resize and updates off-screen rows when scrolled into view",
                visibleOnly && rows[29].RenderSize.Width == 220 && rows[25].RenderSize.Width == 220);
        }
        finally { listWindow.Close(); }

        // ----- ViewportStack wrapped messages resize scroll-anchor preservation (50dc0390) -----
        var words = new ViewportStack();
        var messages = Enumerable.Range(0, 20).Select(i => new TextBlock { Text = string.Concat(Enumerable.Repeat("一段会换行的消息 ", 6)) + i, FontSize = 13, TextWrapping = TextWrapping.Wrap }).ToList();
        foreach (var message in messages) words.Children.Add(message);
        var wordsViewer = new ScrollViewer { Content = words, Width = 300, Height = 200, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Hidden };
        var wordsWindow = new Window { Width = 400, Height = 300, ShowInTaskbar = false, ShowActivated = false, WindowStyle = WindowStyle.None, Left = -20000, Top = -20000, Content = wordsViewer };
        try
        {
            wordsWindow.Show(); Pump();
            wordsViewer.ScrollToVerticalOffset(wordsViewer.ScrollableHeight * 2 / 3); Pump();
            var marker = messages.First(m => m.TranslatePoint(new Point(), wordsViewer).Y >= 0);
            double markerAt = marker.TranslatePoint(new Point(), wordsViewer).Y, extent = wordsViewer.ExtentHeight;
            for (double width = 296; width >= 220; width -= 4) { wordsViewer.Width = width; Pump(); }
            check("ViewportStack keeps off-screen wrapped messages deferred and holds scroll anchor during active resize",
                messages[0].RenderSize.Width == 300 && messages[^1].RenderSize.Width == 300 && Math.Abs(marker.TranslatePoint(new Point(), wordsViewer).Y - markerAt) < 1);
            Wait(400);
            check("ViewportStack settles all wrapped messages after resize while preserving visible scroll anchor",
                messages.All(m => m.RenderSize.Width == 220) && Math.Abs(words.DesiredSize.Height - messages.Sum(m => m.DesiredSize.Height)) < .5
                && wordsViewer.ExtentHeight > extent && Math.Abs(marker.TranslatePoint(new Point(), wordsViewer).Y - markerAt) < 1);
        }
        finally { wordsWindow.Close(); }
    }

    private static void Wait(int milliseconds)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(milliseconds) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
        Pump();
    }

    private static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }
}
