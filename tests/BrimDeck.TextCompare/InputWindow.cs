using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using BrimDeck.Core;
using FontFamily = System.Windows.Media.FontFamily;
using FontWeights = System.Windows.FontWeights;
using Color = System.Windows.Media.Color;

namespace BrimDeck.TextCompare;

// Input boxes to type in, over a 25 % see-through panel as the transparent panel draws them: WPF's own box (gray text, as now)
// and the box whose text is drawn the browser's way, each as one line and as several. Below them, what each costs while
// typing, kept up to date and also written to input-live.log beside the program.
internal sealed class InputWindow : Window
{
    private static readonly Color Text = Color.FromRgb(0xF5, 0xF5, 0xF7);
    private readonly List<Row> _rows = [];
    private readonly TextBlock _stats;
    private readonly Process _process = Process.GetCurrentProcess();
    private TimeSpan _cpuBefore;
    private long _wallBefore;
    private double _cpuNow, _cpuPeak;
    private readonly string _log;
    private readonly int _gc0 = GC.CollectionCount(0), _gc1 = GC.CollectionCount(1), _gc2 = GC.CollectionCount(2);

    private sealed class Row(string name, InputText? overlay)
    {
        public readonly string Name = name;
        public readonly InputText? Overlay = overlay;
        public readonly List<double> Latency = [];
        public long KeyAt;
    }

    // opaque: the panel opaque (black) and the text ClearType: WPF's own through TextClarity, ours blended per channel over the
    // box's background (its 7.8 % white over black).
    public InputWindow(bool opaque = false)
    {
        Title = opaque ? "BrimDeck 输入框对比（背景不透明）" : "BrimDeck 输入框对比（背景透明度 25%）";
        _log = opaque ? System.IO.Path.Combine(AppContext.BaseDirectory, @"input-live-opaque.log") : System.IO.Path.Combine(AppContext.BaseDirectory, @"input-live.log");
        WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = Brushes.Transparent; ResizeMode = ResizeMode.NoResize;
        Topmost = true; SizeToContent = SizeToContent.WidthAndHeight; UseLayoutRounding = true; WindowStartupLocation = WindowStartupLocation.CenterScreen;
        MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed) DragMove(); };
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };

        var muted = new SolidColorBrush(Color.FromRgb(0x9A, 0xA0, 0xAC));
        var stack = new StackPanel { Margin = new Thickness(16, 12, 16, 12), Width = 520 };
        stack.Children.Add(new TextBlock { Text = (opaque ? "输入框对比（背景不透明，ClearType" : "输入框对比（背景透明度 25%，灰度") + "；Esc 关闭；在输入框外按住可拖动）", FontSize = 12, Foreground = muted, Margin = new Thickness(0, 0, 0, 10) });

        foreach (bool several in new[] { false, true })
            foreach (bool drawn in new[] { false, true })
            {
                var box = Box(several);
                FrameworkElement element = box;
                InputText? overlay = null;
                if (drawn)
                {
                    overlay = new InputText(box);
                }
                var name = (several ? "多行，" : "单行，") + (drawn ? "WPF 负责输入、浏览器画法画字" : "WPF 原生输入框（现在的写法）") + (opaque ? "，ClearType" : "");
                var row = new Row(name, overlay);
                _rows.Add(row);
                stack.Children.Add(new TextBlock { Text = name, FontSize = 12, Foreground = muted, Margin = new Thickness(0, several && !drawn ? 14 : 4, 0, 4) });
                stack.Children.Add(element);
                Watch(box, row);
            }

        _stats = new TextBlock { FontSize = 11.5, Foreground = muted, Margin = new Thickness(0, 14, 0, 0), FontFamily = new FontFamily("Cascadia Mono, Consolas, Microsoft YaHei UI"), TextWrapping = TextWrapping.Wrap };
        stack.Children.Add(_stats);
        var root = new Border { Background = new SolidColorBrush(opaque ? Colors.Black : Color.FromArgb(0xBF, 0, 0, 0)), CornerRadius = new CornerRadius(8), Child = stack };
        if (opaque) TextClarity.SetClearType(root, true);
        else TextOptions.SetTextRenderingMode(root, TextRenderingMode.Grayscale);
        Content = root;

        _cpuBefore = _process.TotalProcessorTime; _wallBefore = Stopwatch.GetTimestamp();
        var timer = new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background, (_, _) => Report(), Dispatcher);
        timer.Start();
        Closed += (_, _) => timer.Stop();
    }

    private static TextBox Box(bool several)
    {
        var box = new TextBox
        {
            Width = 480, FontFamily = new FontFamily(UiFonts.PanelChain), FontSize = 13, Foreground = new SolidColorBrush(Text), CaretBrush = new SolidColorBrush(Text),
            Background = new SolidColorBrush(Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF)), BorderThickness = new Thickness(1), Padding = new Thickness(6, 4, 6, 4),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x29, 0xFF, 0xFF, 0xFF)), HorizontalAlignment = HorizontalAlignment.Left,
            SelectionBrush = new SolidColorBrush(Color.FromRgb(0x3A, 0x7B, 0xF6)),
        };
        if (several)
        {
            box.TextWrapping = TextWrapping.Wrap; box.AcceptsReturn = true; box.Height = 110;
            box.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        }
        return box;
    }

    // From the key press to the second frame after the text changed (the frame that draws it has been handed on).
    private static void Watch(TextBox box, Row row)
    {
        box.PreviewKeyDown += (_, _) => row.KeyAt = Stopwatch.GetTimestamp();
        box.TextChanged += (_, _) =>
        {
            long start = row.KeyAt;
            if (start == 0 || Stopwatch.GetElapsedTime(start).TotalMilliseconds > 1000) return;
            row.KeyAt = 0;
            int frames = 0;
            void Tick(object? s, EventArgs e)
            {
                if (++frames < 2) return;
                CompositionTarget.Rendering -= Tick;
                row.Latency.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            }
            CompositionTarget.Rendering += Tick;
        };
    }

    private static string Stats(List<double> values)
    {
        if (values.Count == 0) return "暂无";
        var sorted = values.OrderBy(v => v).ToList();
        double p95 = sorted[Math.Min(sorted.Count - 1, (int)Math.Ceiling(0.95 * sorted.Count) - 1)];
        return $"{values.Count} 次，平均 {values.Average():0.0} ms，95% {p95:0.0} ms，最长 {sorted[^1]:0.0} ms";
    }

    private void Report()
    {
        _process.Refresh();
        var cpu = _process.TotalProcessorTime;
        double wall = Stopwatch.GetElapsedTime(_wallBefore).TotalMilliseconds;
        _cpuNow = wall > 0 ? (cpu - _cpuBefore).TotalMilliseconds / wall * 100 : 0;
        _cpuPeak = Math.Max(_cpuPeak, _cpuNow);
        _cpuBefore = cpu; _wallBefore = Stopwatch.GetTimestamp();
        var lines = new List<string>();
        foreach (var row in _rows)
        {
            lines.Add(row.Name);
            lines.Add($"  按键到画面：{Stats(row.Latency)}");
            if (row.Overlay is { } o)
            {

                lines.Add($"  重画文字：{Stats(o.RenderMs.Skip(1).ToList())}（首次 {(o.RenderMs.Count > 0 ? o.RenderMs[0] : 0):0} ms 不计）");
                lines.Add($"  沿用上一帧 {o.Stale} 次");
            }
        }
        lines.Add("整个进程");
        lines.Add($"  CPU：最近 0.5 秒 {_cpuNow:0.0}%，最高 {_cpuPeak:0.0}%（按一个核心计）");
        lines.Add($"  内存：工作集 {_process.WorkingSet64 / 1048576.0:0} MB，托管堆 {GC.GetTotalMemory(false) / 1048576.0:0.0} MB");
        lines.Add($"  垃圾回收：0 代 {GC.CollectionCount(0) - _gc0} 次，1 代 {GC.CollectionCount(1) - _gc1} 次，2 代 {GC.CollectionCount(2) - _gc2} 次");
        _stats.Text = string.Join(Environment.NewLine, lines);
        try
        {
            File.WriteAllLines(_log,
                [$"{DateTime.Now:HH:mm:ss}", .. lines, .. _rows.Select(r => $"{r.Name} 逐次按键延迟 ms：" + string.Join(" ", r.Latency.Select(v => v.ToString("0"))))]);
        }
        catch (IOException) { }
    }
}
