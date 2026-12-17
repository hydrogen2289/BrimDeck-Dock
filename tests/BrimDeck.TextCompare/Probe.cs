using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BrimDeck.Core;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Forms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace BrimDeck.TextCompare;

// The same few lines drawn by the browser (its own frame, from CapturePreview) and by this harness's rows, saved side by
// side for a pixel comparison. Not a screen capture: each side's own bitmap.
internal static class Probe
{
    internal sealed record Sample(string Text, double Size, string Css, FontFamily Font, FontWeight Weight, string Color, string CssColor);

    private static bool Light;
    // PROBE_FAMILY: a font the user chose, put in front of each line's own chain as UiFonts.Chain does.
    private static string? Family = Environment.GetEnvironmentVariable("PROBE_FAMILY");
    private static Sample[] Samples => (Light ? LightSamples : DarkSamples).Select(s => Family is null ? s
        : s with { Css = Family + "\", \"" + s.Css, Font = new FontFamily(Family + ", " + s.Font.Source) }).ToArray();
    // PROBE_SCALE: the display scale both sides draw at (1.5 for 150 %): ours on a grid of that many pixels to the DIP, the
    // browser with that device scale factor (--force-device-scale-factor), whatever the monitor's own.
    private static double Scale = double.TryParse(Environment.GetEnvironmentVariable("PROBE_SCALE"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var scale) ? scale : 1;
    private static Color Ground => Light ? Color.FromRgb(0xFA, 0xFA, 0xFC) : Colors.Black;

    private static readonly Sample[] DarkSamples =
    [
        new("Antigravity", 17, "Segoe UI Variable Text\", \"Segoe UI\", \"Microsoft YaHei UI", Fonts.Panel, FontWeights.SemiBold, "#F5F5F7", "#F5F5F7"),
        new("随想AI中转站交流群2群", 12.5, "Segoe UI Variable Text\", \"Segoe UI\", \"Microsoft YaHei UI", Fonts.Panel, FontWeights.SemiBold, "#F5F5F7", "#F5F5F7"),
        new("卡卡：就这谁跟你GPT玩了还", 12, "Segoe UI Variable Text\", \"Segoe UI\", \"Microsoft YaHei UI", Fonts.Panel, FontWeights.Normal, "#9EEBEBF5", "rgba(235,235,245,0.62)"),
        new("之前有一个AI提交了它的优化", 19, "Segoe UI Variable Text\", \"Segoe UI\", \"Microsoft YaHei UI", Fonts.Panel, FontWeights.SemiBold, "#F5F5F7", "#F5F5F7"),
        new("但是我怎么感觉现在的内存", 13.5, "Microsoft YaHei", Fonts.Text, FontWeights.Normal, "#F5F5F7", "#F5F5F7"),
        new("七日 421.87M", 12, "Segoe UI Variable Text\", \"Segoe UI\", \"Microsoft YaHei UI", Fonts.Panel, FontWeights.Normal, "#9EEBEBF5", "rgba(235,235,245,0.62)"),
    ];

    // The light theme's colors (Themes/light.json) and the settings window's own lines (SettingsPalette).
    private const string Panel = "Segoe UI Variable Text\", \"Segoe UI\", \"Microsoft YaHei UI";
    private static readonly Sample[] LightSamples =
    [
        new("Antigravity", 17, Panel, Fonts.Panel, FontWeights.SemiBold, "#1D1D1F", "#1D1D1F"),
        new("随想AI中转站交流群2群", 12.5, Panel, Fonts.Panel, FontWeights.SemiBold, "#1D1D1F", "#1D1D1F"),
        new("卡卡：就这谁跟你GPT玩了还", 12, Panel, Fonts.Panel, FontWeights.Normal, "#A6000000", "rgba(0,0,0,0.65)"),
        new("之前有一个AI提交了它的优化", 19, Panel, Fonts.Panel, FontWeights.SemiBold, "#1D1D1F", "#1D1D1F"),
        new("但是我怎么感觉现在的内存", 13.5, "Microsoft YaHei", Fonts.Text, FontWeights.Normal, "#1D1D1F", "#1D1D1F"),
        new("七日 421.87M", 12, Panel, Fonts.Panel, FontWeights.Normal, "#8F000000", "rgba(0,0,0,0.56)"),
        new("外观与语言", 11, Panel, Fonts.Panel, FontWeights.Normal, "#62626F", "#62626F"),
        new("背景透明度 退出 BrimDeck", 13, Panel, Fonts.Panel, FontWeights.SemiBold, "#202027", "#202027"),
    ];

    private const int RowHeight = 40, Left = 20;

    internal static void RenderMatrix(string folder)
    {
        _ = new Application();
        foreach (var scale in new[] { 1, 1.25, 1.5, 1.75, 2, 2.25, 2.5, 3 })
        foreach (var family in new string?[] { null, "DengXian", "Noto Sans SC", "SimHei", "KaiTi", "Microsoft JhengHei", "SimSun" })
        foreach (bool light in new[] { false, true })
        {
            Scale = scale; Family = family; Light = light;
            var dir = Path.Combine(folder, $"{family ?? "default"}-{scale:0.##}-probe{(light ? "-light" : "")}");
            Directory.CreateDirectory(dir);
            Ours(dir);
        }
    }

    public static void Run(string folder, bool light = false)
    {
        Light = light;
        Directory.CreateDirectory(folder);
        _ = new Application();
        Ours(folder);
        Browser(folder);
    }

    // This harness's bitmaps of each sample, as its rows draw them (whole device pixel, phase 0), over black.
    private static void Ours(string folder)
    {
        var renderer = DirectTextRenderer.Current;
        foreach (var (name, way, lcd) in Light ? [("browser-way", Way.Browser, false), ("browser-way-solid", Way.Browser, true)] : new[] { ("browser-way", Way.Browser, false), ("dw-default", Way.DwDefault, false), ("browser-way-solid", Way.Browser, true) })
        {
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                var surface = Ground;
                if (!lcd) surface.A = 191;
                dc.DrawRectangle(new SolidColorBrush(surface), null, new Rect(0, 0, 600, RowHeight * Samples.Length));
                for (int i = 0; i < Samples.Length; i++)
                {
                    var s = Samples[i];
                    var color = ((SolidColorBrush)UI.Brush(s.Color)).Color;
                    var request = new LayoutRequest(s.Text, new TextStyle(s.Font.Source, (float)s.Size, s.Weight.ToOpenTypeWeight()), 65536, false);
                    var layout = renderer.Layout(request);
                    var image = TextImage.At(layout, request, new PixelGrid(Scale, Scale, 0, 0), Left, i * RowHeight + 8, color, false, compact: false);
                    var bitmap = way == Way.Browser ? BrowserRaster.Render(image.Key, layout, color, lcd ? Ground : null) : LegacyRaster.Render(image.Key, layout);
                    dc.DrawImage(bitmap, image.Destination);
                }
            }
            Save(visual, 600, RowHeight * Samples.Length, Path.Combine(folder, $"{name}.png"));
        }
    }

    private static void Save(Visual visual, int width, int height, string path)
    {
        RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.NearestNeighbor);
        var bitmap = new RenderTargetBitmap((int)Math.Round(width * Scale), (int)Math.Round(height * Scale), 96 * Scale, 96 * Scale, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(path);
        encoder.Save(file);
    }

    // The browser's frame of the same lines on a see-through background (75% black), so its text is gray as in the panel.
    private static void Browser(string folder)
    {
        var rows = string.Concat(Samples.Select((s, i) =>
            $"<div style=\"position:absolute; left:{Left}px; top:{i * RowHeight + 8}px; white-space:nowrap; font-family:&quot;{s.Css.Replace("\"", "&quot;")}&quot;; " +
            $"font-size:{s.Size}px; font-weight:{s.Weight.ToOpenTypeWeight()}; color:{s.CssColor}; line-height:normal\">{s.Text}</div>"));
        string Page(string name, string ground)
        {
            var html = $"<!DOCTYPE html><html><head><meta charset=\"utf-8\"><style>html,body{{margin:0;background:transparent;overflow:hidden}}</style></head>" +
                       $"<body><div style=\"position:absolute; inset:0; background:{ground}\"></div>{rows}</body></html>";
            var page = Path.Combine(folder, name);
            File.WriteAllText(page, html);
            return new Uri(page).AbsoluteUri;
        }
        // See-through ground (gray text), then an opaque one (ClearType), each in its own window in turn.
        void Solid()
        {
            var solid = new WebCompareHost(Page("probe-solid.html", Light ? "#FAFAFC" : "#000"), Path.Combine(folder, "browser-solid.png"));
            solid.FormClosed += (_, _) => Application.Current.Shutdown();
            solid.Show();
        }
        var see = new WebCompareHost(Page("probe.html", Light ? "rgba(250,250,252,0.75)" : "rgba(0,0,0,0.75)"), Path.Combine(folder, "browser.png"));
        see.FormClosed += (_, _) => Solid();
        see.Show();
        Application.Current.Run();
    }

    private sealed class WebCompareHost : Forms.Form
    {
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct BlurBehind { public int Flags; public int Enable; public nint Region; public int Transition; }
        [System.Runtime.InteropServices.DllImport("dwmapi.dll")] private static extern int DwmEnableBlurBehindWindow(nint hwnd, ref BlurBehind blur);
        [System.Runtime.InteropServices.DllImport("gdi32.dll")] private static extern nint CreateRectRgn(int left, int top, int right, int bottom);

        private readonly WebView2 _web = new() { Dock = Forms.DockStyle.Fill, DefaultBackgroundColor = Drawing.Color.Transparent };
        private readonly string _uri, _output;

        public WebCompareHost(string uri, string output)
        {
            _uri = uri; _output = output;
            FormBorderStyle = Forms.FormBorderStyle.None; BackColor = Drawing.Color.Black; ShowInTaskbar = false;
            StartPosition = Forms.FormStartPosition.Manual; AutoScaleMode = Forms.AutoScaleMode.None;
            // On the primary monitor's top-left corner, briefly, at the size of the bitmaps above.
            Left = Forms.Screen.PrimaryScreen!.Bounds.Left; Top = Forms.Screen.PrimaryScreen.Bounds.Top;
            Controls.Add(_web);
            Load += async (_, _) => await StartAsync();
        }

        protected override bool ShowWithoutActivation => true;

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            var blur = new BlurBehind { Flags = 1 | 2, Enable = 1, Region = CreateRectRgn(0, 0, -1, -1) };
            DwmEnableBlurBehindWindow(Handle, ref blur);
            double scale = Probe.Scale;
            Width = (int)Math.Round(600 * scale); Height = (int)Math.Round(RowHeight * Samples.Length * scale);
        }

        private async Task StartAsync()
        {
            var options = new CoreWebView2EnvironmentOptions(Probe.Scale == 1 ? null : $"--force-device-scale-factor={Probe.Scale.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
            var environment = await CoreWebView2Environment.CreateAsync(null, Path.Combine(AppContext.BaseDirectory, Probe.Scale == 1 ? "webview-data" : $"webview-data-{Probe.Scale * 100:0}"), options);
            await _web.EnsureCoreWebView2Async(environment);
            var done = new TaskCompletionSource();
            _web.CoreWebView2.NavigationCompleted += (_, _) => done.TrySetResult();
            _web.CoreWebView2.Navigate(_uri);
            await done.Task;
            await Task.Delay(1500);
            await using (var file = File.Create(_output))
                await _web.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, file);
            // Which font files the browser used for each line (DevTools: CSS.getPlatformFontsForNode).
            var ratio = await _web.CoreWebView2.ExecuteScriptAsync("devicePixelRatio");
            var report = new System.Text.StringBuilder($"device dpi {DeviceDpi}, devicePixelRatio {ratio}\n");
            await _web.CoreWebView2.CallDevToolsProtocolMethodAsync("DOM.enable", "{}");
            await _web.CoreWebView2.CallDevToolsProtocolMethodAsync("CSS.enable", "{}");
            var widths = await _web.CoreWebView2.ExecuteScriptAsync("""
                [...document.querySelectorAll("body > div")].slice(1).map(d => {
                    const c = document.createElement("canvas").getContext("2d"), s = getComputedStyle(d);
                    c.font = s.fontWeight + " " + s.fontSize + " " + s.fontFamily;
                    return [d.getBoundingClientRect().x, d.getBoundingClientRect().width, c.measureText(d.textContent).width,
                            [...d.textContent].map(ch => c.measureText(ch).width)];
                })
                """);
            report.AppendLine(widths);
            var doc = System.Text.Json.JsonDocument.Parse(await _web.CoreWebView2.CallDevToolsProtocolMethodAsync("DOM.getDocument", "{\"depth\":-1}"));
            int root = doc.RootElement.GetProperty("root").GetProperty("nodeId").GetInt32();
            var found = System.Text.Json.JsonDocument.Parse(await _web.CoreWebView2.CallDevToolsProtocolMethodAsync("DOM.querySelectorAll", $"{{\"nodeId\":{root},\"selector\":\"body > div\"}}"));
            foreach (var node in found.RootElement.GetProperty("nodeIds").EnumerateArray())
            {
                var fonts = await _web.CoreWebView2.CallDevToolsProtocolMethodAsync("CSS.getPlatformFontsForNode", $"{{\"nodeId\":{node.GetInt32()}}}");
                report.AppendLine(fonts);
            }
            File.WriteAllText(Path.ChangeExtension(_output, ".txt"), report.ToString());
            Close();
        }
    }
}
