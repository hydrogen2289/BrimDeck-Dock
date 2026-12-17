using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using BrimDeck.Core;
using FontFamily = System.Windows.Media.FontFamily;
using FontWeight = System.Windows.FontWeight;
using FontWeights = System.Windows.FontWeights;

namespace BrimDeck.TextCompare;

// Every font a user may choose, at once: each row the same panel lines in that font, drawn the current way (WPF) and the
// browser's way, in a see-through window (25 %) and an opaque one; a browser window shows the same rows for reference.
internal static class FontCompare
{
    internal static readonly (string? Name, string Label)[] Fonts =
    [
        (null, "默认"), ("DengXian", "等线"), ("Noto Sans SC", "Noto Sans SC（思源黑体）"), ("SimHei", "黑体"),
        ("KaiTi", "楷体"), ("Microsoft JhengHei", "微软正黑体"), ("SimSun", "宋体"),
    ];

    internal static readonly (string Text, double Size, bool Semibold, bool Secondary, bool YaHei)[] Lines =
    [
        ("Antigravity 88% 已用", 17, true, false, false),
        ("随想AI中转站交流群2群", 12.5, true, false, false),
        ("卡卡：就这谁跟你GPT玩了还", 12, false, true, false),
        ("但是我怎么感觉现在的内存占用变高了呢？", 13.5, false, false, true),
    ];

    public static void Run()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnLastWindowClose };
        var clear = new FontWindow(25);
        var opaque = new FontWindow(0) { WindowStartupLocation = WindowStartupLocation.Manual };
        clear.Loaded += (_, _) =>
        {
            opaque.Left = clear.Left + 60; opaque.Top = clear.Top + 40; opaque.Show();
            var dpi = VisualTreeHelper.GetDpi(clear);
            new WebCompareForm(page: Page()) { Left = (int)((clear.Left + 120) * dpi.DpiScaleX), Top = (int)((clear.Top + 80) * dpi.DpiScaleY), Width = (int)(1000 * dpi.DpiScaleX), Height = (int)(980 * dpi.DpiScaleY) }.Show();
        };
        app.Run(clear);
    }

    private const string PanelCss = "\"Segoe UI Variable Text\", \"Segoe UI\", \"Microsoft YaHei UI\"";

    // The browser's rows: a see-through column (75 % black) and an opaque one, in each font.
    private static string Page()
    {
        string Cell(string? font) => string.Concat(Lines.Select(l =>
        {
            var chain = (font is null ? "" : $"\"{font}\", ") + (l.YaHei ? "\"Microsoft YaHei\"" : PanelCss);
            var color = l.Secondary ? "rgba(235,235,245,0.62)" : "#F5F5F7";
            return $"<div style='font-family:{chain.Replace("'", "&#39;")}; font-size:{l.Size}px; font-weight:{(l.Semibold ? 600 : 400)}; color:{color}; white-space:nowrap; margin:2px 0'>{l.Text}</div>";
        }));
        var rows = string.Concat(Fonts.Select(f =>
            $"<tr><td class='name'>{f.Label}</td><td class='see'>{Cell(f.Name)}</td><td class='solid'>{Cell(f.Name)}</td></tr>"));
        var html = "<!DOCTYPE html><html><head><meta charset='utf-8'><style>" +
                   "html,body{margin:0;background:transparent;overflow:hidden;app-region:drag;font-family:" + PanelCss + "}" +
                   "table{border-collapse:separate;border-spacing:0 6px;margin:8px}td{padding:6px 12px;vertical-align:top}" +
                   ".name{color:#9AA0AC;font-size:12px;width:120px;background:rgba(0,0,0,0.75)}.see{background:rgba(0,0,0,0.75)}.solid{background:#000}" +
                   "th{color:#9AA0AC;font-size:12px;font-weight:400;text-align:left;padding:4px 12px;background:#000}" +
                   "</style></head><body><table><tr><th>浏览器（Esc 关闭）</th><th>背景透明度 25%（灰度）</th><th>背景不透明（ClearType）</th></tr>" + rows +
                   "</table><script>addEventListener('keydown',e=>{if(e.key==='Escape')chrome.webview.postMessage('close')})</script></body></html>";
        var path = Path.Combine(AppContext.BaseDirectory, "web-fonts.html");
        File.WriteAllText(path, html);
        return path;
    }
}

internal sealed class FontWindow : Window
{
    public FontWindow(int transparency)
    {
        bool translucent = transparency > 0;
        Title = translucent ? "BrimDeck 字体对比（背景透明度 25%）" : "BrimDeck 字体对比（背景不透明）";
        WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = Brushes.Transparent; ResizeMode = ResizeMode.NoResize;
        Topmost = true; SizeToContent = SizeToContent.WidthAndHeight; WindowStartupLocation = WindowStartupLocation.CenterScreen;
        UseLayoutRounding = true;
        MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed) DragMove(); };
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };

        var surface = Colors.Black; surface.A = (byte)Math.Round(255 * (1 - transparency / 100d));
        var root = new Border { Background = new SolidColorBrush(surface), CornerRadius = new CornerRadius(8), Padding = new Thickness(16, 12, 16, 12) };
        // As the panel: ClearType over an opaque surface, grayscale over a see-through one.
        if (translucent) TextOptions.SetTextRenderingMode(root, TextRenderingMode.Grayscale);
        else TextClarity.SetClearType(root, true);
        var grid = new Grid();
        root.Child = grid;
        foreach (var w in new[] { 130.0, 400, 400 }) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(w) });
        var muted = new SolidColorBrush(Color.FromRgb(0x9A, 0xA0, 0xAC));
        string[] heads = [translucent ? "背景透明度 25%（灰度）\nEsc 关闭" : "背景不透明（ClearType）\nEsc 关闭", "原版（现在的 WPF 画法）", "按浏览器的做法"];
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (int i = 0; i < heads.Length; i++)
        {
            var head = new TextBlock { Text = heads[i], FontSize = 12, Foreground = muted, Margin = new Thickness(0, 0, 0, 6) };
            Grid.SetColumn(head, i); grid.Children.Add(head);
        }
        int row = 1;
        foreach (var (name, label) in FontCompare.Fonts)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var line = new Border { Height = 1, Background = new SolidColorBrush(Color.FromArgb(0x80, 0x40, 0x42, 0x48)), VerticalAlignment = VerticalAlignment.Top };
            Grid.SetRow(line, row); Grid.SetColumnSpan(line, 3); grid.Children.Add(line);
            var title = new TextBlock { Text = label, FontSize = 12.5, Foreground = muted, Margin = new Thickness(0, 8, 8, 8) };
            Grid.SetRow(title, row); grid.Children.Add(title);
            for (int c = 0; c < 2; c++)
            {
                var stack = new StackPanel { Margin = new Thickness(0, 8, 12, 8) };
                foreach (var l in FontCompare.Lines)
                {
                    var chain = l.YaHei ? UiFonts.TextChain : UiFonts.PanelChain;
                    var font = new FontFamily(name is null ? chain : name + ", " + chain);
                    var weight = l.Semibold ? FontWeights.SemiBold : FontWeights.Normal;
                    var color = l.Secondary ? "#9EEBEBF5" : "#F5F5F7";
                    FrameworkElement text = c == 0
                        ? new TextBlock { Text = l.Text, FontSize = l.Size, FontFamily = font, FontWeight = weight, Foreground = UI.Brush(color) }
                        : new DwText(Way.Browser, l.Text, l.Size, color, font, weight, 0, false, Colors.Black, lcd: !translucent);
                    text.Margin = new Thickness(0, 2, 0, 2);
                    text.HorizontalAlignment = HorizontalAlignment.Left;
                    stack.Children.Add(text);
                }
                Grid.SetRow(stack, row); Grid.SetColumn(stack, c + 1); grid.Children.Add(stack);
            }
            row++;
        }
        Content = root;
    }
}
