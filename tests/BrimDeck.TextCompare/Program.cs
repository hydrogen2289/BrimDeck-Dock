using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.WIC;
using TextAntialiasMode = Vortice.Direct2D1.TextAntialiasMode;
using FontWeight = System.Windows.FontWeight;
using FontWeights = System.Windows.FontWeights;
using FontFamily = System.Windows.Media.FontFamily;
using Color = System.Windows.Media.Color;
using Size = System.Windows.Size;
using Orientation = System.Windows.Controls.Orientation;
using BrimDeck.Core;

namespace BrimDeck.TextCompare;

// A local window that shows the same panel and collapsed-row text drawn each way, side by side on the real screen.
internal enum Way { Original, WpfGray, DwDefault, DwNoGrid, DwClearType, DwClearTypeNoGrid, Browser, BrowserGray }

internal static class Program
{
    [DllImport("user32.dll")] private static extern bool SetProcessDpiAwarenessContext(nint value);

    [STAThread]
    private static void Main(string[] args)
    {
        SetProcessDpiAwarenessContext(-4);
        if (args is ["labels"]) { LabelChecks.Run(); return; }
        if (args.Length > 0 && args[0] == "params") { WriteParameters(args.Length > 1 ? args[1] : System.IO.Path.Combine(AppContext.BaseDirectory, @"text-params.txt")); return; }
        if (args.Length > 0 && args[0] == "render") { RenderSamples(args[1]); return; }
        if (args.Length > 0 && args[0] == "raster-matrix") { Probe.RenderMatrix(args[1]); return; }
        if (args.Length > 0 && args[0] == "fonts") { FontCompare.Run(); return; }
        if (args.Length > 0 && args[0] == "input-opaque") { new Application { ShutdownMode = ShutdownMode.OnLastWindowClose }.Run(new InputWindow(opaque: true)); return; }
        if (args.Length > 0 && args[0] == "input") { new Application { ShutdownMode = ShutdownMode.OnLastWindowClose }.Run(new InputWindow()); return; }
        if (args is ["input-selection", var output]) { InputProbe.RunSelection(output); return; }
        if (args.Length > 0 && args[0] == "input-probe") { InputProbe.Run(args[1]); return; }
        if (args.Length > 0 && args[0] is "probe" or "probe-light") { Probe.Run(args[1], light: args[0] == "probe-light"); return; }
        var app = new Application { ShutdownMode = ShutdownMode.OnLastWindowClose };
        var opaque = new CompareWindow(0);
        var clear = new CompareWindow(25) { WindowStartupLocation = WindowStartupLocation.Manual };
        var light = new CompareWindow(0, light: true) { WindowStartupLocation = WindowStartupLocation.Manual };
        opaque.Loaded += (_, _) =>
        {
            clear.Left = opaque.Left + 60; clear.Top = opaque.Top + 60; clear.Show();
            light.Left = opaque.Left + 120; light.Top = opaque.Top + 120; light.Show();
            var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(opaque);
            new WebCompareForm { Left = (int)((opaque.Left + 180) * dpi.DpiScaleX), Top = (int)((opaque.Top + 180) * dpi.DpiScaleY), Width = (int)(1100 * dpi.DpiScaleX), Height = (int)(900 * dpi.DpiScaleY) }.Show();
            new WebCompareForm(light: true) { Left = (int)((opaque.Left + 240) * dpi.DpiScaleX), Top = (int)((opaque.Top + 240) * dpi.DpiScaleY), Width = (int)(1100 * dpi.DpiScaleX), Height = (int)(900 * dpi.DpiScaleY) }.Show();
        };
        app.Run(opaque);
    }

    // The prototype's own bitmaps of a few lines, each way and at each scale and vertical pixel phase, enlarged 4 times.
    private static void RenderSamples(string folder)
    {
        _ = new Application();
        Directory.CreateDirectory(folder);
        var renderer = DirectTextRenderer.Current;
        (string Text, double Size, FontFamily Font, FontWeight Weight)[] lines =
        [
            ("Antigravity", 17, Fonts.Panel, FontWeights.SemiBold),
            ("Gemini 5 小时", 12, Fonts.Panel, FontWeights.Normal),
            ("七日 421.87M", 12, Fonts.Panel, FontWeights.Normal),
            ("卡卡：就这谁跟你GPT玩了还", 12, Fonts.Panel, FontWeights.Normal),
            ("但是我怎么感觉现在的内存", 13.5, Fonts.Text, FontWeights.Normal),
            ("小雨 13°C", 12.5, Fonts.Panel, FontWeights.Normal),
        ];
        var report = new List<string>();
        foreach (var (text, size, font, weight) in lines)
        {
            var layout = renderer.Layout(new LayoutRequest(text, new TextStyle(font.Source, (float)size, weight.ToOpenTypeWeight())));
            foreach (double scale in new[] { 1.0, 1.5 })
            {
                double baseline = layout.Baseline * scale;
                report.Add($"{text} | {size} DIP | {scale * 100}% | baseline {baseline:0.###} px | fraction {baseline - Math.Floor(baseline):0.###}");
            }
        }
        File.WriteAllLines(Path.Combine(folder, "baselines.txt"), report);
        foreach (double scale in new[] { 1.0, 1.5 })
            foreach (double phase in new[] { 0.0, 0.5 })
            {
                var visual = new DrawingVisual();
                double y = 6;
                using (var dc = visual.RenderOpen())
                {
                    dc.DrawRectangle(Brushes.Black, null, new Rect(0, 0, 800, 500));
                    foreach (var (text, size, font, weight) in lines)
                    {
                        var request = new LayoutRequest(text, new TextStyle(font.Source, (float)size, weight.ToOpenTypeWeight()));
                        var layout = renderer.Layout(request);
                        double x = 6;
                        foreach (int column in new[] { 0, 1, 2 })
                        {
                            bool compact = column == 1;
                            var grid = new PixelGrid(scale, scale, 0, phase);
                            // Column 2: the default parameters with the baseline moved down onto a whole device pixel.
                            double top = y;
                            if (column == 2)
                            {
                                double baselinePx = y * scale + phase + layout.Baseline * scale;
                                top = y + (Math.Ceiling(baselinePx - 1e-6) - baselinePx) / scale;
                            }
                            var image = TextImage.At(layout, request, grid, x, top, Colors.White, false, compact: compact);
                            dc.DrawImage(LegacyRaster.Render(image.Key, layout), image.Destination);
                            x += 260;
                        }
                        y += size * 1.9;
                    }
                }
                int w = (int)Math.Ceiling(790 * scale), h = (int)Math.Ceiling(y * scale);
                var bitmap = new RenderTargetBitmap(w, h, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
                RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.NearestNeighbor);
                bitmap.Render(visual);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var file = File.Create(Path.Combine(folder, $"scale{scale * 100}-phase{phase}.png"));
                encoder.Save(file);
            }
    }

    // The rendering parameters DirectWrite gives this machine's monitors by default (IDWriteFactory.CreateRenderingParams).
    private static void WriteParameters(string path)
    {
        using var write = DWrite.DWriteCreateFactory<IDWriteFactory>();
        using var defaults = write.CreateRenderingParams();
        using var one = defaults.QueryInterface<IDWriteRenderingParams1>();
        File.WriteAllLines(path, [$"Gamma {defaults.Gamma}", $"EnhancedContrast {defaults.EnhancedContrast}",
            $"GrayscaleEnhancedContrast {one.GrayscaleEnhancedContrast}", $"ClearTypeLevel {defaults.ClearTypeLevel}",
            $"PixelGeometry {defaults.PixelGeometry}", $"RenderingMode {defaults.RenderingMode}"]);
    }
}

// The font a user may choose in settings, put in front of each text's own chain as UiFonts.Chain does. F in any window moves
// every window to the next one.
internal static class FontChoice
{
    private static readonly (string? Name, string Label)[] Choices =
    [
        (null, "默认"), ("DengXian", "等线"), ("Noto Sans SC", "Noto Sans SC（思源黑体）"), ("SimHei", "黑体"),
        ("KaiTi", "楷体"), ("Microsoft JhengHei", "微软正黑体"), ("SimSun", "宋体"),
    ];
    private static int _index;
    public static string? Name => Choices[_index].Name;
    public static string Label => Choices[_index].Label;
    public static event Action? Changed;
    public static void Next() { _index = (_index + 1) % Choices.Length; Changed?.Invoke(); }
    public static FontFamily Pick(FontFamily font) => Name is null ? font : new FontFamily(Name + ", " + font.Source);
}

internal sealed class CompareWindow : Window
{
    private readonly bool _light;
    // The panel's surface: the dark theme's #000000, the light theme's #FAFAFC (Themes/dark.json, light.json).
    private Color Surface => _light ? Color.FromRgb(0xFA, 0xFA, 0xFC) : Colors.Black;
    private int _transparency;
    private bool Translucent => _transparency > 0;

    public CompareWindow(int transparency, bool light = false)
    {
        _transparency = transparency; _light = light;
        WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = Brushes.Transparent; ResizeMode = ResizeMode.NoResize;
        Topmost = true; SizeToContent = SizeToContent.WidthAndHeight; WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ShowInTaskbar = true;
        UseLayoutRounding = true;
        MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed) DragMove(); };
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) Close();
            else if (e.Key == Key.F) FontChoice.Next();
            // The see-through window: Up and Down change the transparency by 5 %, as the setting's slider does (0 %–90 %).
            else if (Translucent && e.Key is Key.Up or Key.Down)
            {
                _transparency = Math.Clamp(_transparency + (e.Key == Key.Up ? 5 : -5), 5, 90);
                Build();
            }
        };
        Build();
        FontChoice.Changed += Build;
        Closed += (_, _) => FontChoice.Changed -= Build;
    }

    private void Build()
    {
        Title = _light ? "BrimDeck 文字画法对比（浅色主题，白底黑字）" : Translucent ? $"BrimDeck 文字画法对比（背景透明度 {_transparency}%）" : "BrimDeck 文字画法对比（背景不透明）";
        var muted = new SolidColorBrush(_light ? Color.FromRgb(0x6B, 0x6B, 0x78) : Color.FromRgb(0x9A, 0xA0, 0xAC));
        var strong = new SolidColorBrush(_light ? Color.FromRgb(0x1D, 0x1D, 0x1F) : Color.FromRgb(0xE6, 0xE8, 0xEF));
        var surface = Surface; surface.A = (byte)Math.Round(255 * (1 - _transparency / 100d));
        var root = new Border { Background = new SolidColorBrush(surface), CornerRadius = new CornerRadius(8), Padding = new Thickness(16, 12, 16, 12) };
        // As the panel's content (MainWindow.xaml IslandContent, MainWindow.ApplySurface): over an opaque surface every element has
        // the ClearType hint; over a see-through one the text is smoothed in grayscale.
        if (Translucent) TextOptions.SetTextRenderingMode(root, TextRenderingMode.Grayscale);
        else TextClarity.SetClearType(root, true);
        var grid = new Grid();
        root.Child = grid;
        double[] widths = _light ? [190, 280, 440, 280, 200] : [190, 280, 440, 280, 250];
        foreach (var w in widths) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(w) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        string font = $"字体：{FontChoice.Label}（F 切换）";
        string[] heads = _light ? ["浅色主题，白底黑字" + Environment.NewLine + font, "用量页", "通知详情", "通知列表", "设置页同样的文字"]
            : [(Translucent ? $"背景透明度 {_transparency}%（↑↓ 调整）" : "背景不透明") + Environment.NewLine + font, "用量页", "通知详情", "通知列表", "收起栏"];
        for (int i = 0; i < heads.Length; i++)
        {
            var head = new TextBlock { Text = heads[i], FontSize = 12, Foreground = muted, Margin = new Thickness(0, 0, 0, 8) };
            if (i == 0) head.FontWeight = FontWeights.SemiBold;
            Grid.SetColumn(head, i); grid.Children.Add(head);
        }

        (Way Way, string Name, string Note)[] ways = Translucent
            ?
            [
                (Way.Original, "原版", "现在的写法：背景透明时面板与收起栏都改用 WPF 灰度"),
                (Way.DwDefault, "DirectWrite 系统默认", "原型的用量页：灰度，网格对齐"),
                (Way.DwNoGrid, "DirectWrite 关闭网格对齐", "原型的收起栏：灰度，按小数像素放置"),
                (Way.Browser, "按浏览器的做法", "照 Chromium 源码：ClearType 精度画字形后平均成灰度、按字色补偿伽马、按字体 gasp 选渲染方式、基线取整、横向四分之一像素"),
            ]
            :
            [
                (Way.Original, "原版", _light ? "现在的写法：面板 WPF ClearType" : "现在的写法：面板 WPF ClearType，收起栏按整像素或轮廓"),
                (Way.WpfGray, "WPF 原生灰度", "WPF 自己的灰度文字"),
                (Way.DwDefault, "DirectWrite 系统默认", "原型的用量页：灰度，网格对齐"),
                (Way.DwNoGrid, "DirectWrite 关闭网格对齐", "原型的收起栏：灰度，按小数像素放置"),
                (Way.DwClearType, "DirectWrite ClearType", "原型未使用，供参考：不透明底色上的 ClearType，网格对齐"),
                (Way.DwClearTypeNoGrid, "DirectWrite ClearType 关闭网格对齐", "原型未使用，供参考：不透明底色上的 ClearType，按小数像素放置"),
                (Way.Browser, "按浏览器的做法", "照 Chromium 源码：ClearType 精度画字形后平均成灰度、按字色补偿伽马、按字体 gasp 选渲染方式、基线取整、横向四分之一像素"),
                (Way.BrowserGray, "浏览器的灰度画法", "与上一行相同，只是不按通道上色，改用背景透明时的灰度"),
            ];
        int row = 1;
        foreach (var (way, name, note) in ways)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var line = new Border { Height = 1, Background = new SolidColorBrush(_light ? Color.FromRgb(0xE0, 0xE0, 0xE6) : Color.FromArgb(0x80, 0x40, 0x42, 0x48)), VerticalAlignment = VerticalAlignment.Top };
            Grid.SetRow(line, row); Grid.SetColumnSpan(line, widths.Length); grid.Children.Add(line);

            var label = new StackPanel { Margin = new Thickness(0, 8, 12, 8) };
            label.Children.Add(new TextBlock { Text = name, FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = strong });
            label.Children.Add(new TextBlock { Text = note, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0), Foreground = muted });
            Grid.SetRow(label, row); grid.Children.Add(label);

            FrameworkElement[] cells = _light ? [Usage(way), NoticeDetail(way), NoticeList(way), SettingsWords(way)] : [Usage(way), NoticeDetail(way), NoticeList(way), Compact(way)];
            for (int c = 0; c < cells.Length; c++)
            {
                var cell = cells[c];
                cell.Margin = new Thickness(0, 8, 16, 8);
                if (way == Way.WpfGray) TextOptions.SetTextRenderingMode(cell, TextRenderingMode.Grayscale);
                Grid.SetRow(cell, row); Grid.SetColumn(cell, c + 1); grid.Children.Add(cell);
            }
            row++;
        }
        Content = root;
    }

    private string Primary => _light ? "#1D1D1F" : UI.Primary;
    private string Secondary => _light ? "#A6000000" : UI.Secondary;
    private string Tertiary => _light ? "#8F000000" : UI.Tertiary;

    private FrameworkElement T(Way way, string text, double size, string color, FontFamily font, FontWeight? weight = null, double wrap = 0, bool tabular = false)
    {
        font = FontChoice.Pick(font);
        if (way is Way.Original or Way.WpfGray)
        {
            var block = new TextBlock { Text = text, FontSize = size, FontFamily = font, FontWeight = weight ?? FontWeights.Normal, Foreground = UI.Brush(color) };
            if (wrap > 0) { block.TextWrapping = TextWrapping.Wrap; block.Width = wrap; }
            return block;
        }
        return new DwText(way, text, size, color, font, weight ?? FontWeights.Normal, wrap, tabular, Surface, lcd: !Translucent);
    }

    private static StackPanel Across(params FrameworkElement[] items)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var item in items) { item.VerticalAlignment = VerticalAlignment.Bottom; panel.Children.Add(item); }
        return panel;
    }

    private static FrameworkElement Gap(double width) => new Border { Width = width };

    private FrameworkElement Usage(Way way)
    {
        var stack = new StackPanel();
        var title = Across(T(way, "Antigravity", 17, Primary, Fonts.Panel, FontWeights.SemiBold), Gap(8), T(way, "Ultra", 11, Tertiary, Fonts.Panel));
        title.Margin = new Thickness(0, 0, 0, 8); stack.Children.Add(title);
        var label = new DockPanel { LastChildFill = false, Width = 250, HorizontalAlignment = HorizontalAlignment.Left };
        label.Children.Add(T(way, "Gemini 5 小时", 12, Secondary, Fonts.Panel));
        var reset = T(way, "54 分后", 11, Tertiary, Fonts.Panel); DockPanel.SetDock(reset, Dock.Right); reset.HorizontalAlignment = HorizontalAlignment.Right;
        label.Children.Add(reset);
        stack.Children.Add(label);
        var number = Across(T(way, "88%", 20, Primary, Fonts.Display, FontWeights.SemiBold, tabular: true), Gap(3), T(way, "已用", 11, Tertiary, Fonts.Panel));
        number.Margin = new Thickness(0, 2, 0, 8); stack.Children.Add(number);
        stack.Children.Add(Across(T(way, "今日", 12, Tertiary, Fonts.Panel), Gap(8), T(way, "297.86M", 12, Secondary, Fonts.Panel, tabular: true), Gap(28),
            T(way, "$132.63", 12, Primary, Fonts.Panel, FontWeights.SemiBold, tabular: true)));
        var week = Across(T(way, "七日", 12, Tertiary, Fonts.Panel), Gap(8), T(way, "421.87M", 12, Secondary, Fonts.Panel, tabular: true), Gap(28),
            T(way, "$173.70", 12, Primary, Fonts.Panel, FontWeights.SemiBold, tabular: true));
        week.Margin = new Thickness(0, 4, 0, 0); stack.Children.Add(week);
        return stack;
    }

    private FrameworkElement NoticeDetail(Way way)
    {
        var stack = new StackPanel();
        stack.Children.Add(T(way, "Claude Code · BrimDeck", 12, Secondary, Fonts.Panel));
        var title = T(way, "之前有一个AI提交了它的优化，就是特别…", 19, Primary, Fonts.Panel, FontWeights.SemiBold);
        title.Margin = new Thickness(0, 2, 0, 8); stack.Children.Add(title);
        stack.Children.Add(T(way, "指令", 12, Secondary, Fonts.Panel));
        var body = T(way, "之前有一个AI提交了它的优化，就是特别是性能上面的优化，但是我怎么感觉现在的内存占用变高了呢？", 13.5, Primary, Fonts.Text, wrap: 420);
        body.Margin = new Thickness(0, 4, 0, 0); stack.Children.Add(body);
        return stack;
    }

    // The settings window's own lines, as SettingsWindow draws them: a section title (11, secondary) and row titles (13, semibold,
    // primary) in the settings font (SettingsFont(UiFontRole.Panel), the panel chain) and the light settings colors (SettingsPalette).
    private FrameworkElement SettingsWords(Way way)
    {
        var stack = new StackPanel();
        stack.Children.Add(T(way, "外观与语言", 11, "#62626F", Fonts.Panel));
        foreach (var title in new[] { "语言", "缩放", "背景透明度", "退出 BrimDeck" })
        {
            var line = T(way, title, 13, "#202027", Fonts.Panel, FontWeights.SemiBold);
            line.Margin = new Thickness(0, 9, 0, 0);
            stack.Children.Add(line);
        }
        return stack;
    }

    private FrameworkElement NoticeList(Way way)
    {
        var stack = new StackPanel();
        foreach (var (title, preview, when) in new[] { ("claude交流1群", "卡卡：就这谁跟你GPT玩了还", "12 条 · 1 分钟前"), ("随想AI中转站交流群2群", "OranImp：或者再买一个家宽，不过太贵了", "8 条 · 2 分钟前") })
        {
            var head = new DockPanel { LastChildFill = false, Width = 260, HorizontalAlignment = HorizontalAlignment.Left };
            head.Children.Add(T(way, title, 12.5, Primary, Fonts.Panel, FontWeights.SemiBold));
            var time = T(way, when, 11, Tertiary, Fonts.Panel); DockPanel.SetDock(time, Dock.Right); head.Children.Add(time);
            stack.Children.Add(head);
            var second = T(way, preview, 12, Secondary, Fonts.Panel);
            second.Margin = new Thickness(0, 3, 0, 12); stack.Children.Add(second);
        }
        return stack;
    }

    private FrameworkElement Compact(Way way)
    {
        var stack = new StackPanel();
        (string Text, double Size, FontWeight Weight, string Color)[] first = [("22:12", 12.5, FontWeights.SemiBold, "#FFFFFF"), ("CPU 12%", 12, FontWeights.Normal, "#E6E8EF"), ("小雨 13°C", 12.5, FontWeights.Normal, "#E6E8EF")];
        (string Text, double Size, FontWeight Weight, string Color)[] second = [("晴天 · 周杰伦", 12.5, FontWeights.Normal, "#FFFFFF"), ("FPS", 7.5, FontWeights.SemiBold, "#B4B8C2"), ("144", 12, FontWeights.SemiBold, "#FFFFFF")];
        foreach (var items in new[] { first, second })
        {
            var strip = new Border { Background = Translucent ? Brushes.Transparent : Brushes.Black, CornerRadius = new CornerRadius(16), Height = 32, Width = 230, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 10),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x30, 0x32, 0x38)), BorderThickness = new Thickness(1) };
            if (way is Way.DwDefault or Way.DwClearType or Way.DwClearTypeNoGrid or Way.Browser or Way.BrowserGray)
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(14, 0, 0, 0) };
                foreach (var item in items)
                {
                    var text = T(way, item.Text, item.Size, item.Color, Fonts.Panel, item.Weight, tabular: true);
                    text.VerticalAlignment = VerticalAlignment.Center; text.Margin = new Thickness(0, 0, 12, 0);
                    row.Children.Add(text);
                }
                strip.Child = row;
            }
            else strip.Child = new CompactSample(way, items);
            stack.Children.Add(strip);
        }
        return stack;
    }

}

// The collapsed row drawn by the original CompactText (c989184e) or by the prototype's.
internal sealed class CompactSample(Way way, (string Text, double Size, FontWeight Weight, string Color)[] items) : FrameworkElement
{
    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip, x = 14, middle = RenderSize.Height / 2;
        foreach (var item in items)
        {
            var face = Fonts.Face(UiFontRole.Panel, item.Weight);
            var brush = UI.Brush(item.Color);
            x += way == Way.DwNoGrid
                ? CompactText.Draw(dc, this, item.Text, face, item.Size, brush, x, middle, dpi)
                : OriginalCompactText.Draw(dc, this, item.Text, face, item.Size, brush, x, middle, dpi);
            x += 12;
        }
    }
}

// Panel text drawn by DirectWrite into a bitmap placed on whole device pixels, as the prototype's DirectTextBlock does.
internal sealed class DwText : FrameworkElement
{
    private readonly Way _way;
    private readonly LayoutRequest _request;
    private readonly Color _color, _back;
    private readonly TextPlacement _placement;
    private readonly bool _lcd;

    public DwText(Way way, string text, double size, string color, FontFamily font, FontWeight weight, double wrap, bool tabular, Color back, bool lcd = false)
    {
        _way = way; _back = back; _lcd = lcd;
        _color = ((SolidColorBrush)UI.Brush(color)).Color;
        _request = new LayoutRequest(text, new TextStyle(font.Source, (float)size, weight.ToOpenTypeWeight(), Tabular: tabular), wrap > 0 ? (float)wrap : 65536, wrap > 0);
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.NearestNeighbor);
        // As DirectTextBlock: drawn again whenever layout moves it to another pixel phase.
        _placement = new TextPlacement(this);
    }

    protected override Size MeasureOverride(Size available)
    {
        var layout = DirectTextRenderer.Current.Layout(_request);
        return new Size(_request.Wrap ? _request.Width : layout.Metrics.WidthIncludingTrailingWhitespace, layout.Metrics.Height);
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        InvalidateMeasure();
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var grid = _placement.At(dpi);
        var layout = DirectTextRenderer.Current.Layout(_request);
        var image = TextImage.At(layout, _request, grid, 0, 0, _color, false, compact: _way == Way.DwNoGrid);
        var bitmap = _way is Way.DwClearType or Way.DwClearTypeNoGrid ? ClearTypeRaster.Render(image.Key, layout, _back, _way == Way.DwClearTypeNoGrid)
            : _way is Way.Browser or Way.BrowserGray ? BrowserRaster.Render(image.Key, layout, _color, _lcd && _way == Way.Browser ? _back : null)
            : LegacyRaster.Render(image.Key, layout);
        dc.DrawImage(bitmap, image.Destination);
        // Where the bitmap lands on the window's device pixels: both corners should be whole numbers.
        try
        {
            var window = Window.GetWindow(this);
            var source = PresentationSource.FromVisual(this);
            if (window != null && source?.CompositionTarget is { } target)
            {
                var a = PointToScreen(image.Destination.TopLeft);
                var b = PointToScreen(image.Destination.BottomRight);
                File.AppendAllText(System.IO.Path.Combine(AppContext.BaseDirectory, @"text-placement.log"),
                    $"{window.Title} | dpi {dpi} | {_way} | {_request.Text} | grid {grid.X} {grid.PhaseX:0.###},{grid.PhaseY:0.###} | device {a.X:0.###},{a.Y:0.###} - {b.X:0.###},{b.Y:0.###} | bitmap {bitmap.PixelWidth}x{bitmap.PixelHeight}\n");
            }
        }
        catch { }
    }
}

// DirectWrite ClearType needs an opaque target: the text is drawn over the panel's own surface color.
internal static class ClearTypeRaster
{
    private static readonly ID2D1Factory Draw = D2D1.D2D1CreateFactory<ID2D1Factory>();
    private static readonly IWICImagingFactory Wic = new();
    private static readonly IDWriteFactory3 Write = DWrite.DWriteCreateFactory<IDWriteFactory3>();
    private static readonly IDWriteRenderingParams Parameters = Write.CreateRenderingParams();
    // The system's own values, with the outline placed at fractional pixels as the prototype's collapsed row does.
    private static readonly IDWriteRenderingParams3 Free = MakeFree();
    private static IDWriteRenderingParams3 MakeFree()
    {
        using var one = Parameters.QueryInterface<IDWriteRenderingParams1>();
        return Write.CreateCustomRenderingParams(one.Gamma, one.EnhancedContrast, one.GrayscaleEnhancedContrast, one.ClearTypeLevel,
            one.PixelGeometry, RenderingMode1.NaturalSymmetric, GridFitMode.Disabled);
    }

    public static BitmapSource Render(DirectTextRenderer.RasterKey key, DirectLayout layout, Color back, bool free)
    {
        using var bitmap = Wic.CreateBitmap((uint)key.Width, (uint)key.Height, Vortice.WIC.PixelFormat.Format32bppBGR);
        using var target = Draw.CreateWicBitmapRenderTarget(bitmap, new RenderTargetProperties(RenderTargetType.Software,
            new Vortice.DCommon.PixelFormat(Vortice.DXGI.Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Ignore),
            (float)(96 * key.ScaleX), (float)(96 * key.ScaleY), RenderTargetUsage.None, FeatureLevel.Default));
        target.TextAntialiasMode = TextAntialiasMode.Cleartype;
        target.TextRenderingParams = free ? Free : Parameters;
        float a = key.Color.A / 255f;
        float Mix(byte c, byte b) => (c * a + b * (1 - a)) / 255f;
        using var brush = target.CreateSolidColorBrush(new Vortice.Mathematics.Color4(Mix(key.Color.R, back.R), Mix(key.Color.G, back.G), Mix(key.Color.B, back.B), 1));
        target.BeginDraw();
        target.Clear(new Vortice.Mathematics.Color4(back.R / 255f, back.G / 255f, back.B / 255f, 1));
        target.DrawTextLayout(new System.Numerics.Vector2((float)(key.OriginX / key.ScaleX), (float)(key.OriginY / key.ScaleY)), layout.Native, brush, DrawTextOptions.NoSnap);
        target.EndDraw().CheckError();
        var pixels = new byte[key.Width * key.Height * 4];
        bitmap.CopyPixels((uint)key.Width * 4, pixels);
        var image = BitmapSource.Create(key.Width, key.Height, 96 * key.ScaleX, 96 * key.ScaleY, PixelFormats.Bgr32, null, pixels, key.Width * 4);
        image.Freeze();
        return image;
    }
}

// The previous system-parameter raster, kept only as a comparison control.
internal static class LegacyRaster
{
    private static readonly IDWriteFactory3 Write = DWrite.DWriteCreateFactory<IDWriteFactory3>();
    private static readonly ID2D1Factory _draw = D2D1.D2D1CreateFactory<ID2D1Factory>();
    private static readonly IWICImagingFactory _wic = new();
    private static readonly IDWriteRenderingParams _parameters;
    private static readonly IDWriteRenderingParams3 _compactParameters;

    static LegacyRaster()
    {
        _parameters = Write.CreateRenderingParams();
        using var defaults = _parameters.QueryInterface<IDWriteRenderingParams1>();
        _compactParameters = Write.CreateCustomRenderingParams(defaults.Gamma, defaults.EnhancedContrast,
            defaults.GrayscaleEnhancedContrast, 0, PixelGeometry.Flat, RenderingMode1.NaturalSymmetric, GridFitMode.Disabled);
    }

    // OriginX/Y are device pixels inside the tightly bounded bitmap. DWrite lays out in DIPs.
    internal static BitmapSource Render(DirectTextRenderer.RasterKey key, DirectLayout layout)
    {
        using var bitmap = _wic.CreateBitmap((uint)key.Width, (uint)key.Height, Vortice.WIC.PixelFormat.Format32bppPBGRA);
        using var target = _draw.CreateWicBitmapRenderTarget(bitmap, new RenderTargetProperties(RenderTargetType.Software,
            new Vortice.DCommon.PixelFormat(Vortice.DXGI.Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
            (float)(96 * key.ScaleX), (float)(96 * key.ScaleY), RenderTargetUsage.None, FeatureLevel.Default));
        target.TextAntialiasMode = key.Aliased ? TextAntialiasMode.Aliased : TextAntialiasMode.Grayscale;
        target.TextRenderingParams = key.Compact && !key.Aliased ? _compactParameters : _parameters;
        ID2D1SolidColorBrush Brush(Color c) => target.CreateSolidColorBrush(new Vortice.Mathematics.Color4(c.R / 255f, c.G / 255f, c.B / 255f, c.A / 255f));
        using var brush = Brush(key.Color);
        using var tailBrush = key.Request.Tail.HasValue ? Brush(key.TailColor) : null;
        var range = key.Request.Tail is { } tail ? new TextRange((uint)tail.Start, (uint)(key.Request.Text.Length - tail.Start)) : default;
        if (tailBrush != null) layout.Native.SetDrawingEffect(tailBrush, range);
        try
        {
            target.BeginDraw();
            target.Clear(new Vortice.Mathematics.Color4(0, 0, 0, 0));
            target.DrawTextLayout(new System.Numerics.Vector2((float)(key.OriginX / key.ScaleX), (float)(key.OriginY / key.ScaleY)),
                layout.Native, brush, DrawTextOptions.NoSnap);
            target.EndDraw().CheckError();
        }
        finally { if (tailBrush != null) layout.Native.SetDrawingEffect(null, range); }
        var pixels = new byte[checked(key.Width * key.Height * 4)];
        bitmap.CopyPixels((uint)key.Width * 4, pixels);
        var image = BitmapSource.Create(key.Width, key.Height, 96 * key.ScaleX, 96 * key.ScaleY, PixelFormats.Pbgra32, null, pixels, key.Width * 4);
        image.Freeze();
        return image;
    }
}
