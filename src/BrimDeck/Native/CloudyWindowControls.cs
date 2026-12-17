using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace BrimDeck.Native;

// Even ui.inspect puts Cloudy into its two-second automation quiet period. Its Windows
// accessibility provider exposes the same buttons without suppressing clicks on the tray.
internal static class CloudyWindowControls
{
    internal sealed record Window(string Name, string Title, bool Visible, bool Minimized);
    private static readonly string[] Labels = ["打开正在播放", "喜欢", "取消喜欢", "评论", "上一首",
        "顺序播放", "列表循环", "单曲循环", "随机播放"];
    private static readonly Condition Buttons = new AndCondition(
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
        new OrCondition(Labels.Select(label => (Condition)new PropertyCondition(AutomationElement.NameProperty, label)).ToArray()));

    internal static CloudyControls Read(int pid, Window window, bool nowPlaying)
    {
        try
        {
            var surface = FindSurface(pid, window.Title);
            if (surface == 0) return new(null, null);
            var root = AutomationElement.FromHandle(surface);
            if (window.Minimized) FitMinimizedSurface(surface);
            // A hidden MyGo window processes accessibility actions and refreshes labels on its
            // next paint. Request that frame on the drawing surface without showing the window.
            // MyGo draws a frame for every WM_PAINT. RedrawWindow(RDW_UPDATENOW) would ask for
            // the same frame without a time limit; this message gives up on a hung Cloudy.
            // CloudyMediaConnection reads the controls once per song, so a hidden Cloudy draws
            // a frame for it once per song, or every two seconds while the music page is open.
            if ((!window.Visible || window.Minimized) &&
                SendMessageTimeout(surface, 0x000F /* WM_PAINT */, 0, 0, 2 /* SMTO_ABORTIFHUNG */, 250, out _) == 0)
                return new(null, null);
            var cache = new CacheRequest();
            cache.Add(AutomationElement.NameProperty);
            cache.Add(AutomationElement.BoundingRectangleProperty);
            cache.Add(AutomationElement.IsEnabledProperty);
            cache.Add(AutomationElement.IsOffscreenProperty);
            cache.Add(InvokePattern.Pattern);
            AutomationElementCollection elements;
            using (cache.Activate()) elements = root.FindAll(TreeScope.Descendants, Buttons);
            double scale = GetDpiForWindow(surface) is var dpi and > 0 ? 96.0 / dpi : 1;
            var buttons = new List<CloudyNode>(elements.Count);
            foreach (AutomationElement element in elements)
            {
                var info = element.Cached;
                var bounds = info.BoundingRectangle;
                if (!info.IsEnabled || info.IsOffscreen || bounds.IsEmpty || bounds.Width <= 0 || bounds.Height <= 0 ||
                    !element.TryGetCachedPattern(InvokePattern.Pattern, out var invoke) ||
                    TreeWalker.RawViewWalker.GetParent(element) is not { } parent) continue;
                bounds.Scale(scale, scale);
                buttons.Add(new(info.Name, string.Join(".", parent.GetRuntimeId()), bounds, ((InvokePattern)invoke).Invoke));
            }
            return CloudyControls.Read(buttons, nowPlaying, window.Name == "mini");
        }
        catch (Exception ex) when (Lost(ex)) { return new(null, null); }
    }

    internal static bool Lost(Exception ex) => ex is ElementNotAvailableException or ElementNotEnabledException
        or InvalidOperationException or COMException or TimeoutException or UnauthorizedAccessException;

    // Some MyGo versions collapse the child drawing surface to 0 x 0 on minimize. Give only
    // that child its restored layout size so a frame still contains the transport controls.
    private static void FitMinimizedSurface(nint surface)
    {
        var window = GetParent(surface);
        var placement = new WindowPlacement { Length = Marshal.SizeOf<WindowPlacement>() };
        if (!GetClientRect(surface, out var client) || client.Right > 0 && client.Bottom > 0 ||
            !GetWindowPlacement(window, ref placement) || !IsIconic(window)) return;
        int width = placement.Normal.Right - placement.Normal.Left, height = placement.Normal.Bottom - placement.Normal.Top;
        if (width > 0 && height > 0)
            SetWindowPos(surface, 0, 0, 0, width, height, 0x4016 /* ASYNCWINDOWPOS | NOACTIVATE | NOZORDER | NOMOVE */);
    }

    private static nint FindSurface(int pid, string title)
    {
        if (string.IsNullOrEmpty(title)) return 0;
        for (nint window = 0; (window = FindWindowEx(0, window, "MyGoWindow", title)) != 0;)
        {
            GetWindowThreadProcessId(window, out int owner);
            if (owner == pid) return FindWindowEx(window, 0, "MyGoSurface", null);
        }
        return 0;
    }

    [StructLayout(LayoutKind.Sequential)] private struct RectI { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct WindowPlacement
    { public int Length, Flags, Show, MinX, MinY, MaxX, MaxY; public RectI Normal; }
    [DllImport("user32.dll")] private static extern nint GetParent(nint window);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint window);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint window, out RectI rect);
    [DllImport("user32.dll")] private static extern bool GetWindowPlacement(nint window, ref WindowPlacement placement);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out int pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint FindWindowEx(nint parent, nint after, string className, string? title);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint window);
    [DllImport("user32.dll")] private static extern nint SendMessageTimeout(nint window, uint message, nint wParam, nint lParam,
        uint flags, uint timeout, out nint result);
}
