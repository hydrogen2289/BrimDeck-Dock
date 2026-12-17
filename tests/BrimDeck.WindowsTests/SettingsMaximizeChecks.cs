using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using BrimDeck.Native;

// Regression (issue #368): maximized settings window fills each screen's work area at its PerMonitorV2 DPI and restores cleanly.
internal static class SettingsMaximizeChecks
{
    public static void Run(Action<string, bool> check)
    {
        var previous = SetThreadDpiAwarenessContext(new IntPtr(-4)); // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2
        try { RunPerMonitor(check); }
        finally { SetThreadDpiAwarenessContext(previous); }
    }

    private static void RunPerMonitor(Action<string, bool> check)
    {
        var screens = new List<(IntPtr Monitor, RECT Bounds, RECT Work)>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (monitor, _, _, _) =>
        {
            var info = new MONITORINFO { Size = Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfo(monitor, ref info)) screens.Add((monitor, info.Monitor, info.Work));
            return true;
        }, IntPtr.Zero);
        check("This machine has a screen to maximize on", screens.Count > 0);
        foreach (var (monitor, bounds, work) in screens)
        {
            uint dpi = GetDpiForMonitor(monitor, 0, out uint x, out _) == 0 ? x : 96;
            string name = $"{bounds.Right - bounds.Left}x{bounds.Bottom - bounds.Top} at {dpi * 100 / 96}%";
            var window = new Window { Width = 400, Height = 300, ShowInTaskbar = false, ShowActivated = false };
            SettingsChrome.Apply(window);
            var handle = new WindowInteropHelper(window).EnsureHandle();
            SetWindowLong(handle, -20, GetWindowLong(handle, -20) | 0x00080000); // WS_EX_LAYERED
            SetLayeredWindowAttributes(handle, 0, 0, 2); // LWA_ALPHA, fully transparent
            SetWindowPos(handle, IntPtr.Zero, work.Left + 40, work.Top + 40, 400, 300, 0x0004 | 0x0010);
            try
            {
                window.Show();
                ShowWindow(handle, 3); // SW_MAXIMIZE
                window.UpdateLayout();
                GetWindowRect(handle, out var rect);
                bool fits = rect.Left == work.Left && rect.Top == work.Top && rect.Right == work.Right && rect.Bottom == work.Bottom;
                var toDevice = PresentationSource.FromVisual(window)!.CompositionTarget!.TransformToDevice;
                double expected = GetDpiForWindow(handle) / 96.0;
                bool scaledAndLaid = Math.Abs(toDevice.M11 - expected) < 0.001 && Math.Abs(toDevice.M22 - expected) < 0.001
                    && Math.Abs(window.ActualHeight * toDevice.M22 - (work.Bottom - work.Top)) <= 1
                    && Math.Abs(window.ActualWidth * toDevice.M11 - (work.Right - work.Left)) <= 1;
                window.WindowState = WindowState.Normal;
                GetWindowRect(handle, out rect);
                check($"Maximized settings window fills work area at screen DPI and restores ({name})",
                    fits && scaledAndLaid && rect.Right - rect.Left < work.Right - work.Left);
            }
            finally { window.Close(); }
        }
    }

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MONITORINFO { public int Size; public RECT Monitor, Work; public uint Flags; }
    private delegate bool MonitorEnum(IntPtr monitor, IntPtr dc, IntPtr rect, IntPtr data);
    [DllImport("user32")] private static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonitorEnum callback, IntPtr data);
    [DllImport("user32")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);
    [DllImport("shcore")] private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint x, out uint y);
    [DllImport("user32")] private static extern bool GetWindowRect(IntPtr window, out RECT rect);
    [DllImport("user32")] private static extern uint GetDpiForWindow(IntPtr window);
    [DllImport("user32", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(IntPtr window, int index);
    [DllImport("user32", EntryPoint = "SetWindowLongW")] private static extern int SetWindowLong(IntPtr window, int index, int value);
    [DllImport("user32")] private static extern bool SetLayeredWindowAttributes(IntPtr window, uint key, byte alpha, uint flags);
    [DllImport("user32")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("user32")] private static extern bool ShowWindow(IntPtr window, int command);
    [DllImport("user32")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
}
