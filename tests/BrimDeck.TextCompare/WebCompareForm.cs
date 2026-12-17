using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Forms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace BrimDeck.TextCompare;

// A see-through window with a browser (WebView2) in it, made the way Tauri makes its transparent windows: the window gets
// per-pixel alpha from DWM blur-behind with an empty region (no blur), and the browser's own background is transparent,
// so whatever the page leaves see-through shows the desktop.
internal sealed class WebCompareForm : Forms.Form
{
    [StructLayout(LayoutKind.Sequential)]
    private struct BlurBehind { public int Flags; public int Enable; public nint Region; public int Transition; }
    [DllImport("dwmapi.dll")] private static extern int DwmEnableBlurBehindWindow(nint hwnd, ref BlurBehind blur);
    [DllImport("gdi32.dll")] private static extern nint CreateRectRgn(int left, int top, int right, int bottom);

    private readonly WebView2 _web = new() { Dock = Forms.DockStyle.Fill, DefaultBackgroundColor = Drawing.Color.Transparent };

    private readonly bool _light;
    private readonly string? _page;

    public WebCompareForm(bool light = false, string? page = null)
    {
        _light = light; _page = page;
        Text = page != null ? "BrimDeck 字体对比（浏览器 WebView2）" : light ? "BrimDeck 文字画法对比（浏览器 WebView2，浅色主题）" : "BrimDeck 文字画法对比（浏览器 WebView2，透明窗口）";
        // Above the comparison windows, which stay on top too, so that it is not hidden behind them.
        TopMost = true;
        FormBorderStyle = Forms.FormBorderStyle.None;
        BackColor = Drawing.Color.Black;
        StartPosition = Forms.FormStartPosition.Manual;
        AutoScaleMode = Forms.AutoScaleMode.None;
        ShowInTaskbar = true;
        Controls.Add(_web);
        Load += async (_, _) => await StartAsync();
        FontChoice.Changed += ShowFont;
        FormClosed += (_, _) => FontChoice.Changed -= ShowFont;
    }

    private async void ShowFont()
    {
        if (_web.CoreWebView2 is null) return;
        var name = System.Text.Json.JsonSerializer.Serialize(FontChoice.Name);
        var label = System.Text.Json.JsonSerializer.Serialize(FontChoice.Label);
        await _web.CoreWebView2.ExecuteScriptAsync($"setFont({name}, {label})");
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        var blur = new BlurBehind { Flags = 1 | 2, Enable = 1, Region = CreateRectRgn(0, 0, -1, -1) };
        DwmEnableBlurBehindWindow(Handle, ref blur);
    }

    private async Task StartAsync()
    {
        var data = Path.Combine(AppContext.BaseDirectory, "webview-data");
        var environment = await CoreWebView2Environment.CreateAsync(null, data);
        await _web.EnsureCoreWebView2Async(environment);
        _web.CoreWebView2.Settings.IsNonClientRegionSupportEnabled = true;
        _web.CoreWebView2.WebMessageReceived += async (_, message) =>
        {
            var what = message.TryGetWebMessageAsString();
            if (what == "close") Close();
            else if (what == "font") FontChoice.Next();
            else if (what == "capture" && _page is null) await CaptureAsync();
        };
        _web.CoreWebView2.NavigationCompleted += (_, _) => ShowFont();
        _web.CoreWebView2.Navigate(_page is { } page ? new Uri(page).AbsoluteUri : new Uri(Path.Combine(AppContext.BaseDirectory, "web-compare.html")).AbsoluteUri + (_light ? "?light" : ""));
    }

    // The browser's own frame of the page (not the screen), to read whether its text came out with color fringes (ClearType)
    // or in gray. See-through pixels keep their alpha in the PNG.
    private async Task CaptureAsync()
    {
        var path = _light ? System.IO.Path.Combine(AppContext.BaseDirectory, @"text-compare\webview-frame-light.png") : System.IO.Path.Combine(AppContext.BaseDirectory, @"text-compare\webview-frame.png");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using var file = File.Create(path);
        await _web.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, file);
    }
}
