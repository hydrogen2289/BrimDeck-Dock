using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BrimDeck.Core;
using FontFamily = System.Windows.Media.FontFamily;
using FontWeight = System.Windows.FontWeight;
using FontWeights = System.Windows.FontWeights;
using Color = System.Windows.Media.Color;

namespace BrimDeck.TextCompare;

// Records the actual input adorner used by the application.
internal sealed class InputText
{
    private readonly TextBox _box;
    private InputInk? _ink;
    public readonly List<double> RenderMs = [];
    public double LastAlignment;
    public Color? Ground;
    public bool MeasureAlignment;
    public int Skipped;
    private readonly Dictionary<int, (int Count, double X, DirectLayout Layout)> _sample = [];
    public int Stale => _ink?.RetriedFrames ?? 0;

    public InputText(TextBox box)
    {
        _box = box;
        box.Loaded += (_, _) =>
        {
            _ink = InputInk.Attach(box) ?? throw new InvalidOperationException("The input viewport has no adorner layer.");
            _ink.MeasuredFrame = (elapsed, ground) => { Ground = ground; RenderMs.Add(elapsed); };
            _ink.MeasuredLine = (start, count, x, layout) =>
            {
                if (MeasureAlignment) _sample[start] = (count, x, layout);
            };
        };
    }

    public void CheckAlignment()
    {
        foreach (var (start, sample) in _sample) CheckPositions(start, sample.Count, sample.X, sample.Layout);
        _sample.Clear();
    }

    private void CheckPositions(int start, int count, double x, DirectLayout layout)
    {
        for (int i = 0; i < count; i++)
        {
            var rect = _box.GetRectFromCharacterIndex(start + i);
            if (rect.IsEmpty || !double.IsFinite(rect.X)) { Skipped++; continue; }
            layout.Native.HitTestTextPosition((uint)i, false, out float ours, out _, out _);
            var at = _box.TranslatePoint(rect.TopLeft, _ink);
            LastAlignment = Math.Max(LastAlignment, Math.Abs(at.X - (x + ours)) * VisualTreeHelper.GetDpi(_box).PixelsPerDip);
        }
    }
}

internal static class InputProbe
{
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern nint GetThreadDesktop(uint thread);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetUserObjectInformation(nint obj, int index, StringBuilder name, int length, out int needed);

    internal static void RunSelection(string folder)
    {
        var name = new StringBuilder(256);
        if (!GetUserObjectInformation(GetThreadDesktop(GetCurrentThreadId()), 2, name, name.Capacity * 2, out _) ||
            !name.ToString().StartsWith("BrimDeckTextProbe-", StringComparison.Ordinal))
            throw new InvalidOperationException("Use private_selection.py to run the focused selection check on an isolated desktop.");
        Run(folder, selectionOnly: true);
    }

    private const string Typed = "之前有一个AI提交了它的优化，就是特别是性能上面的优化 but the memory usage went up 但是我怎么感觉现在的内存占用变高了呢？Antigravity 88% 已用 297.86M $132.63";

    // Over an opaque background: (1) ours, kept see-through where no channel is covered, gives over the background exactly the
    // opaque blend; (2) a selection under the text still shows, as in WPF's own box. Both boxes rendered off screen (with the
    // window, so that its adorners are in), the same characters selected.
    private static async Task OpaqueChecks(Window window, TextBox plain, TextBox drawn, InputText overlay, string chain, Color color, Color back, string folder, List<string> report, bool focused = false)
    {
        report.Add("== 不透明底的核对");
        var line = drawn.GetLineText(drawn.GetLastVisibleLineIndex()).TrimEnd('\r', '\n');
        var request = new LayoutRequest(line, new TextStyle(chain, 13f, 400), 65536, false);
        var layout = DirectTextRenderer.Current.Layout(request);
        double dpi = VisualTreeHelper.GetDpi(window).PixelsPerDip;
        var image = TextImage.At(layout, request, PixelGrid.Of(drawn, dpi), 0.3, 13, color, false, compact: false);
        var keyed = BrowserRaster.Render(image.Key, layout, color, back);
        var solid = BrowserRaster.Render(image.Key, layout, color, back, solid: true);
        int w = keyed.PixelWidth, h = keyed.PixelHeight;
        byte[] k = new byte[w * h * 4], o = new byte[w * h * 4];
        keyed.CopyPixels(k, w * 4, 0); solid.CopyPixels(o, w * 4, 0);
        int worst = 0, clear = 0;
        int[] bg = [back.B, back.G, back.R];
        for (int i = 0; i < k.Length; i += 4)
        {
            int a = k[i + 3];
            if (a == 0) clear++;
            for (int c = 0; c < 3; c++) worst = Math.Max(worst, Math.Abs(k[i + c] + (bg[c] * (255 - a) + 127) / 255 - o[i + c]));
        }
        report.Add($"   只在有字处不透明的画法叠在底色上，与整块不透明的画法相差最多 {worst}/255；整行位图 {w}×{h}，其中 {clear * 100.0 / (w * h):0}% 的像素完全透明");

        foreach (var box in new[] { plain, drawn }) { box.ScrollToHome(); box.Select(2, 10); }
        await Frames(3);
        // The selection's color over the box (the box draws it SelectionOpacity opaque): pixels within 6 of it are band without text.
        foreach (var (name, box) in new[] { ("原生", plain), ("新画法", drawn) })
        {
            if (focused)
            {
                window.Activate();
                box.Focus();
                if (!box.IsKeyboardFocused) throw new InvalidOperationException("No keyboard focus on private probe desktop.");
                box.ScrollToHome();
                box.Select(2, 10);
                await Frames(3);
            }
            var shot = new RenderTargetBitmap((int)Math.Ceiling(window.ActualWidth * dpi), (int)Math.Ceiling(window.ActualHeight * dpi), 96 * dpi, 96 * dpi, PixelFormats.Pbgra32);
            shot.Render(window);
            var png = new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(shot));
            using (var file = File.Create(Path.Combine(folder, focused ? $"focused-{name}.png" : "opaque-selection.png"))) png.Save(file);
            int sw = shot.PixelWidth;
            byte[] all = new byte[sw * shot.PixelHeight * 4];
            shot.CopyPixels(all, sw * 4, 0);
            var from = box.GetRectFromCharacterIndex(box.SelectionStart);
            var to = box.GetRectFromCharacterIndex(box.SelectionStart + box.SelectionLength);
            var a = box.TranslatePoint(from.TopLeft, window); var b = box.TranslatePoint(to.BottomRight, window);
            int x0 = (int)Math.Ceiling(a.X * dpi) + 1, x1 = (int)Math.Floor(b.X * dpi) - 1, y0 = (int)Math.Ceiling(a.Y * dpi) + 1, y1 = (int)Math.Floor(b.Y * dpi) - 1;
            double op = box.SelectionOpacity;
            var band = (R: back.R * (1 - op) + 0x0A * op, G: back.G * (1 - op) + 0x84 * op, B: back.B * (1 - op) + 0xFF * op);
            int bandPixels = 0, total = 0;
            for (int y = y0; y <= y1; y++)
                for (int x = x0; x <= x1; x++)
                {
                    int i = (y * sw + x) * 4;
                    total++;
                    if (Math.Abs(all[i + 2] - band.R) <= 6 && Math.Abs(all[i + 1] - band.G) <= 6 && Math.Abs(all[i] - band.B) <= 6) bandPixels++;
                }
            if (focused && bandPixels == 0) throw new InvalidOperationException($"Missing active selection in {name}.");
            report.Add($"   {name}：选中 10 个字，选中区域 {x1 - x0 + 1}×{y1 - y0 + 1} 像素（{x0},{y0}）中显示为选中底色的占 {bandPixels * 100.0 / Math.Max(1, total):0}%");
        }
        foreach (var box in new[] { plain, drawn }) box.Select(box.Text.Length, 0);
        await Frames(2);
    }

    public static void Run(string folder) => Run(folder, selectionOnly: false);

    private static void Run(string folder, bool selectionOnly)
    {
        Directory.CreateDirectory(folder);
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var chain = UiFonts.PanelChain;
        var color = Color.FromRgb(0xF5, 0xF5, 0xF7);

        // PROBE_MULTILINE: boxes of several lines (wrapping, Enter for a new line, 110 high so that the text scrolls).
        bool several = Environment.GetEnvironmentVariable("PROBE_MULTILINE") == "1";
        string typed = several ? Typed + '\n' + Typed + "\n\n" + Typed : Typed;
        // PROBE_OPAQUE: the panel opaque (black), the text ClearType: WPF's own with TextClarity, ours blended per channel over
        // the box's background (7.8 % white over black).
        bool opaque = selectionOnly || Environment.GetEnvironmentVariable("PROBE_OPAQUE") == "1";
        Color? back = opaque ? Color.FromRgb(0x14, 0x14, 0x14) : null;
        TextBox Box()
        {
            var box = new TextBox
            {
                Width = 320, FontFamily = new FontFamily(chain), FontSize = 13, Foreground = new SolidColorBrush(color), CaretBrush = new SolidColorBrush(color),
                Background = new SolidColorBrush(Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF)), BorderThickness = new Thickness(1), Padding = new Thickness(6, 4, 6, 4),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x29, 0xFF, 0xFF, 0xFF)), HorizontalAlignment = HorizontalAlignment.Left,
                SelectionBrush = new SolidColorBrush(Color.FromRgb(0x0A, 0x84, 0xFF)), IsInactiveSelectionHighlightEnabled = true,
            };
            if (several) { box.TextWrapping = TextWrapping.Wrap; box.AcceptsReturn = true; box.Height = 110; box.VerticalScrollBarVisibility = ScrollBarVisibility.Auto; }
            box.Background.Freeze();
            return box;
        }
        var plain = Box();
        var drawn = Box();
        var overlay = new InputText(drawn);
        var cell = new Grid { Margin = new Thickness(0, 12, 0, 0) };
        cell.Children.Add(drawn);
        var stack = new StackPanel { Margin = new Thickness(16) };
        stack.Children.Add(plain); stack.Children.Add(cell);
        // As the panel with its background 25 % see-through: a layered window, gray text.
        var root = new Border { Background = new SolidColorBrush(opaque ? Colors.Black : Color.FromArgb(0xBF, 0, 0, 0)), CornerRadius = new CornerRadius(8), Child = stack };
        root.Background.Freeze();
        if (opaque) TextClarity.SetClearType(root, true);
        else TextOptions.SetTextRenderingMode(root, TextRenderingMode.Grayscale);
        // Out of sight and not activated, so that it takes neither the screen nor the keyboard from whoever is at the computer.
        var window = new Window
        {
            WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent, ShowActivated = false, ShowInTaskbar = false,
            SizeToContent = SizeToContent.WidthAndHeight, Left = -4000, Top = -4000, Content = root, UseLayoutRounding = true,
        };
        var report = new List<string>();
        window.Loaded += async (_, _) =>
        {
            try
            {
                await Frames(10);
                if (selectionOnly)
                {
                    plain.Text = drawn.Text = Typed;
                    await Frames(3);
                    await OpaqueChecks(window, plain, drawn, overlay, chain, color, back!.Value, folder, report, focused: true);
                    File.WriteAllLines(Path.Combine(folder, "selection.txt"), report);
                    window.Dispatcher.BeginInvokeShutdown(System.Windows.Threading.DispatcherPriority.Normal);
                    app.Shutdown();
                    return;
                }
                foreach (var (name, box) in new[] { ("WPF 原生输入框", plain), ("WPF 负责输入、浏览器画法画字", drawn) })
                {
                    var latency = new List<double>();
                    var alignment = new List<(int Length, double Worst)>();
                    int before = overlay.RenderMs.Count;
                    int gc0 = GC.CollectionCount(0), gc1 = GC.CollectionCount(1), gc2 = GC.CollectionCount(2);
                    long allocated = GC.GetTotalAllocatedBytes();
                    foreach (var ch in typed)
                    {
                        long start = Stopwatch.GetTimestamp();
                        // Typing at the end, as a key press does: the box's own edit path, TextChanged, layout and drawing.
                        box.SelectionStart = box.Text.Length;
                        overlay.MeasureAlignment = box == drawn && (box.Text.Length + 1) % 10 == 0;
                        box.SelectedText = ch.ToString();
                        box.SelectionStart = box.Text.Length;
                        await Frames(2);
                        overlay.MeasureAlignment = false;
                        latency.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                        if (!several && box == drawn && box.Text.Length % 10 == 0)
                        {
                            overlay.CheckAlignment();
                            alignment.Add((box.Text.Length, overlay.LastAlignment));
                        }
                    }
                    report.Add($"   逐字耗时 ms：" + string.Join(" ", latency.Select(v => v.ToString("0"))));
                    report.Add(several ? $"== {name}：多行，逐字输入 {typed.Length} 个字符（含换行，输入框 320×110，自动换行，超出后纵向滚动）"
                        : $"== {name}：逐字输入 {typed.Length} 个字符（输入框宽 320，超出后横向滚动）");
                    report.Add($"   垃圾回收：0 代 {GC.CollectionCount(0) - gc0} 次，1 代 {GC.CollectionCount(1) - gc1} 次，2 代 {GC.CollectionCount(2) - gc2} 次；分配 {(GC.GetTotalAllocatedBytes() - allocated) / 1048576.0:0.0} MB");
                    report.Add($"   从输入到画面提交（两个渲染帧）：平均 {latency.Average():0.0} ms，95% {Percentile(latency, 0.95):0.0} ms，最长 {latency.Max():0.0} ms");
                    if (box == drawn)
                    {
                        var ms = overlay.RenderMs.Skip(before).ToList();
                        report.Add($"   每次重画文字（排版 + 栅格化 + 灰度换算）：{ms.Count} 次，平均 {ms.Average():0.00} ms，95% {Percentile(ms, 0.95):0.00} ms，最长 {ms.Max():0.00} ms");
                        report.Add($"   沿用上一帧 {overlay.Stale} 次；跳过字符位置 {overlay.Skipped} 个");
                        if (!several) report.Add("   字符位置与输入框的偏差（设备像素，最大值）：" + string.Join("，", alignment.Select(a => $"{a.Length} 字 {a.Worst:0.00}")));
                    }
                }
                report.Add($"输入文字绘制底色：{overlay.Ground?.ToString() ?? "灰度"}");
                if (opaque) await OpaqueChecks(window, plain, drawn, overlay, chain, color, back!.Value, folder, report);
                if (several)
                {
                    var random = new Random(7);
                    (string Name, Action<TextBox> Act)[] phases =
                    [
                        ("在中间插入", b => { b.SelectionStart = b.Text.Length / 3; b.SelectionLength = 0; b.SelectedText = "字"; }),
                        ("在末尾退格", b => { b.Select(b.Text.Length - 1, 1); b.SelectedText = ""; }),
                        ("在中间删除", b => { b.Select(b.Text.Length / 2, 1); b.SelectedText = ""; }),
                        ("向上滚动一行", b => b.LineUp()),
                        ("向下滚动一行", b => b.LineDown()),
                        ("移动光标并选中", b => { b.Select(random.Next(b.Text.Length - 5), 5); }),
                        ("模拟输入法组字（n→ni→nih→你好，在末尾）", b =>
                        {
                            int at = b.Text.Length;
                            b.Select(at, 0); b.SelectedText = "n";
                            b.Select(at, 1); b.SelectedText = "ni";
                            b.Select(at, 2); b.SelectedText = "nih";
                            b.Select(at, 3); b.SelectedText = "你好";
                            b.Select(at + 2, 0);
                        }),
                        ("模拟输入法组字（在中间）", b =>
                        {
                            int at = b.Text.Length / 2;
                            b.Select(at, 0); b.SelectedText = "s";
                            b.Select(at, 1); b.SelectedText = "sh";
                            b.Select(at, 2); b.SelectedText = "是";
                            b.Select(at + 1, 0);
                        }),
                        ("回车换行", b => { b.SelectionStart = b.Text.Length / 2; b.SelectionLength = 0; b.SelectedText = Environment.NewLine; }),
                    ];
                    report.Add("== 多行的其他操作（各 30 次）");
                    foreach (var (phase, act) in phases)
                    {
                        var parts = new List<string>();
                        foreach (var (name, box) in new[] { ("原生", plain), ("新画法", drawn) })
                        {
                            int stale = overlay.Stale, renders = overlay.RenderMs.Count;
                            double offsetBefore = box.VerticalOffset;
                            var latency = new List<double>();
                            for (int k = 0; k < 30; k++)
                            {
                                long start = Stopwatch.GetTimestamp();
                                act(box);
                                await Frames(2);
                                latency.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                            }
                            parts.Add($"{name} 平均 {latency.Average():0.0} ms，最长 {latency.Max():0.0} ms，滚动位置 {offsetBefore:0}→{box.VerticalOffset:0}" + (box == drawn ? $"，重画 {overlay.RenderMs.Count - renders} 次，沿用上一帧 {overlay.Stale - stale} 次" : ""));
                        }
                        report.Add($"   {phase}：" + string.Join("；", parts));
                    }
                    await CheckWrappedTail(window, drawn);
                    report.Add("   固定行高 19 DIP，滚动到底后末行字符可见。");
                }
                report.Add($"显示缩放：{VisualTreeHelper.GetDpi(window).PixelsPerDip * 100:0}%");
                if (overlay.Stale != 0 || overlay.Skipped != 0)
                    throw new InvalidOperationException($"Input reused {overlay.Stale} old frames and missed {overlay.Skipped} character positions.");
            }
            catch (Exception e) { Environment.ExitCode = 1; report.Add(e.ToString()); }
            File.WriteAllLines(Path.Combine(folder, "input-probe.txt"), report);
            app.Shutdown();
        };
        window.Show();
        app.Run();
    }

    private static async Task CheckWrappedTail(Window window, TextBox box)
    {
        TextBlock.SetLineHeight(box, 19);
        TextBlock.SetLineStackingStrategy(box, LineStackingStrategy.BlockLineHeight);
        box.Text = new string('测', 288);
        box.CaretIndex = box.Text.Length;
        box.ScrollToEnd();
        await Frames(2);
        var left = box.GetRectFromCharacterIndex(box.Text.Length - 2);
        var right = box.GetRectFromCharacterIndex(box.Text.Length - 2, trailingEdge: true);
        if (left.IsEmpty || right.IsEmpty || right.X <= left.X)
            throw new InvalidOperationException("Missing character bounds in the last wrapped line.");
        var dpi = VisualTreeHelper.GetDpi(window);
        var shot = new RenderTargetBitmap((int)Math.Ceiling(window.ActualWidth * dpi.DpiScaleX),
            (int)Math.Ceiling(window.ActualHeight * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        shot.Render(window);
        var a = box.TranslatePoint(left.TopLeft, window);
        var b = box.TranslatePoint(right.BottomRight, window);
        var area = new Int32Rect((int)Math.Ceiling(a.X * dpi.DpiScaleX), (int)Math.Ceiling(a.Y * dpi.DpiScaleY),
            (int)Math.Floor((b.X - a.X) * dpi.DpiScaleX), (int)Math.Floor((b.Y - a.Y) * dpi.DpiScaleY));
        var pixels = new byte[area.Width * area.Height * 4];
        shot.CopyPixels(area, pixels, area.Width * 4, 0);
        for (int i = 0; i < pixels.Length; i += 4)
            if (pixels[i] > 120 && pixels[i + 1] > 120 && pixels[i + 2] > 120) return;
        throw new InvalidOperationException("The last wrapped line is visible but has no ink.");
    }

    private static double Percentile(List<double> values, double p)
    {
        var sorted = values.OrderBy(v => v).ToList();
        return sorted[Math.Min(sorted.Count - 1, (int)Math.Ceiling(p * sorted.Count) - 1)];
    }

    private static Task Frames(int count)
    {
        var done = new TaskCompletionSource();
        int seen = 0;
        void Tick(object? s, EventArgs e)
        {
            if (++seen < count) return;
            CompositionTarget.Rendering -= Tick;
            done.TrySetResult();
        }
        CompositionTarget.Rendering += Tick;
        return done.Task;
    }
}
