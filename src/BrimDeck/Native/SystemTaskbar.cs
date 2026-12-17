using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace BrimDeck.Native;

// Hides and restores the Windows system taskbar, following PixelPerch's explorer.rs behaviour. While the dock runs
// with the takeover switch on, Explorer's bar is switched to auto-hide (so the strip it reserves is freed) and its
// windows are hidden. Its original auto-hide setting is written to a marker file *before* anything changes, so every
// restore path (quit, the watchdog, the next start) can put it back exactly:
//
//   hide()    → marker (autohide_was) → ABM_SETSTATE autohide → SW_HIDE all tray windows → keeper hook
//   restore() → SW_SHOWNA all → autohide back to the marker's value → marker cleared
//
// Explorer shows its bar again now and then on its own (an app asking for attention, a screen coming or going); the
// Keeper WinEvent hook hides it again the moment that happens. A marker left by a run that did not end cleanly is
// recovered at startup, and a watchdog process restores the bar if BrimDeck crashes.
internal static class SystemTaskbar
{
    private sealed class Marker
    {
        public bool AutohideWas;
        public string ToText() => "autohide_was=" + (AutohideWas ? 1 : 0) + "\n";
        public static Marker? Parse(string text)
        {
            string body = text.Trim();
            const string prefix = "autohide_was=";
            if (!body.StartsWith(prefix, StringComparison.Ordinal)) return null;
            return body[prefix.Length..] switch { "1" => new Marker { AutohideWas = true }, "0" => new Marker(), _ => null };
        }
    }

    private const int SwHide = 0, SwShowNA = 8, SwMaximize = 3;
    private const uint AbsAutohide = 0x1, AbmGetState = 0x4, AbmSetState = 0xA;
    private const uint EventObjectShow = 0x8002, ObjidWindow = 0, WineventOutOfContext = 0;
    private const uint SmShuttingDown = 0x2000;
    private const uint ProcessSynchronize = 0x00100000;
    private const uint SpiGetWorkArea = 0x0030;
    private const uint SwpNoZorder = 0x4, SwpNoActivate = 0x10, SwpAsyncWindowPos = 0x4000;

    private static IntPtr _keeperHook;
    private static bool _hidden;
    private static readonly object Gate = new();

    internal static bool IsHidden => _hidden;

    // ---- Marker ----

    private static string MarkerPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BrimDeck", "taskbar-hidden.txt");

    private static void WriteMarker(Marker m)
    {
        try
        {
            var path = MarkerPath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, m.ToText());
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static Marker? ReadMarker()
    {
        try { return File.Exists(MarkerPath) ? Marker.Parse(File.ReadAllText(MarkerPath)) ?? new Marker() : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static void ClearMarker()
    {
        try { if (File.Exists(MarkerPath)) File.Delete(MarkerPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    // ---- Taskbar windows ----

    // Explorer's taskbar windows (main and per-monitor), never one of ours.
    private static List<IntPtr> ExplorerTrays()
    {
        var trays = new List<IntPtr>();
        uint me = (uint)Environment.ProcessId;
        foreach (var handle in WindowsOfClass("Shell_TrayWnd").Concat(WindowsOfClass("Shell_SecondaryTrayWnd")))
            if (GetWindowThreadProcessId(handle, out var pid) != 0 && pid != me) trays.Add(handle);
        return trays;
    }

    private static IEnumerable<IntPtr> WindowsOfClass(string className)
    {
        var handles = new List<IntPtr>();
        IntPtr after = IntPtr.Zero;
        while (FindWindowEx(IntPtr.Zero, after, className, null) is { } found && found != IntPtr.Zero)
        {
            handles.Add(found);
            after = found;
        }
        return handles;
    }

    private static IntPtr MainTray()
    {
        foreach (var handle in ExplorerTrays())
        {
            var name = new StringBuilder(32);
            GetClassName(handle, name, name.Capacity);
            if (name.ToString() == "Shell_TrayWnd") return handle;
        }
        return IntPtr.Zero;
    }

    // ---- AppBar state ----

    private static bool AutohideOn(IntPtr main)
    {
        var data = AppBarData(main);
        return ((uint)SHAppBarMessage(AbmGetState, ref data) & AbsAutohide) != 0;
    }

    private static void SetAutohide(IntPtr main, bool on)
    {
        var data = AppBarData(main);
        data.lParam = on ? (nint)AbsAutohide : 0;
        SHAppBarMessage(AbmSetState, ref data);
    }

    private static APPBARDATA AppBarData(IntPtr window) => new() { cbSize = (uint)Marshal.SizeOf<APPBARDATA>(), hWnd = window };

    // ---- Hide / restore ----

    // Hides the taskbar, saving what to restore first. An existing marker (a restore that didn't finish) is kept, so
    // the original setting is never overwritten by our own auto-hide.
    internal static void Apply(bool hide)
    {
        lock (Gate)
        {
            if (hide == _hidden) { if (hide) Rehide(); return; }
            if (!hide) { Restore(); return; }
            var main = MainTray();
            if (main == IntPtr.Zero) { _hidden = false; return; }
            var marker = ReadMarker();
            if (marker is null)
            {
                marker = new Marker { AutohideWas = AutohideOn(main) };
                WriteMarker(marker);
            }
            SetAutohide(main, true);
            Rehide();
            StartKeeper();
            _hidden = true;
            FreeBottomStrip();
        }
    }

    // The bottom taskbar's strip: auto-hide frees it from the work area, but windows already maximized keep the
    // bottom edge the old work area gave them. The ones that touch it move down to the screen's edge, as PixelPerch's
    // workarea.rs moves them; nothing is announced, so Explorer never argues back.
    private static void FreeBottomStrip()
    {
        var work = new RECT();
        SystemParametersInfoW(SpiGetWorkArea, 0, ref work, 0);
        int screenBottom = GetSystemMetrics(1 /* SM_CYSCREEN */);
        const int framePx = 24;
        EnumWindows((handle, _) =>
        {
            if (!IsWindowVisible(handle) || IsIconic(handle) || !IsZoomed(handle)) return true;
            if (!GetWindowRect(handle, out var r)) return true;
            // A maximized window's frame hangs a frame's width outside the work area.
            if (Math.Abs(r.Bottom - work.Bottom) > framePx || Math.Abs(r.Top - work.Top) > framePx) return true;
            if (r.Bottom >= screenBottom) return true;
            SetWindowPos(handle, IntPtr.Zero, r.Left, r.Top, r.Right - r.Left, screenBottom - r.Top, SwpNoZorder | SwpNoActivate | SwpAsyncWindowPos);
            return true;
        }, IntPtr.Zero);
    }

    // Hides the taskbar windows again; Explorer may have shown one on its own.
    internal static void Rehide()
    {
        foreach (var tray in ExplorerTrays()) ShowWindow(tray, SwHide);
    }

    // Shows the taskbar again with its original auto-hide setting and clears the marker.
    internal static void Restore()
    {
        lock (Gate)
        {
            var marker = ReadMarker();
            foreach (var tray in ExplorerTrays()) ShowWindow(tray, SwShowNA);
            var main = MainTray();
            if (main != IntPtr.Zero && marker is not null) SetAutohide(main, marker.AutohideWas);
            ClearMarker();
            StopKeeper();
            _hidden = false;
        }
    }

    // A marker left by a run that didn't end cleanly means the taskbar may still be hidden; put it back first.
    internal static void RecoverAtStartup()
    {
        if (ReadMarker() is null) return;
        Restore();
    }

    // ---- Keeper: hides the taskbar the moment Explorer shows it again ----

    private static void StartKeeper()
    {
        if (_keeperHook != IntPtr.Zero) return;
        var main = MainTray();
        if (main == IntPtr.Zero || GetWindowThreadProcessId(main, out var pid) == 0 || pid == 0) return;
        _keeperHook = SetWinEventHook(EventObjectShow, EventObjectShow, IntPtr.Zero, KeeperCallback, pid, 0, WineventOutOfContext);
    }

    private static void StopKeeper()
    {
        if (_keeperHook == IntPtr.Zero) return;
        UnhookWinEvent(_keeperHook);
        _keeperHook = IntPtr.Zero;
    }

    private static void KeeperCallback(IntPtr hook, uint evt, IntPtr hwnd, int obj, int child, uint thread, uint time)
    {
        if (obj != ObjidWindow || child != 0 || hwnd == IntPtr.Zero) return;
        var name = new StringBuilder(64);
        GetClassName(hwnd, name, name.Capacity);
        if (name.ToString() is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd") ShowWindow(hwnd, SwHide);
    }

    // ---- Watchdog ----

    // Starts the watchdog: a second copy of this exe that waits for this process to end and restores the taskbar if
    // it was left hidden (a crash, a kill). Not while Windows shuts down: the next start takes over a still-hidden
    // taskbar instead of blinking it.
    internal static void SpawnWatchdog()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (exe is null || !File.Exists(exe)) return;
            Process.Start(new ProcessStartInfo(exe, $"--watchdog {Environment.ProcessId}") { UseShellExecute = false, CreateNoWindow = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException) { }
    }

    // Watchdog mode: wait for the main process to end, then restore the taskbar if it was left hidden.
    internal static void RunWatchdog(string pidText)
    {
        if (!uint.TryParse(pidText, out var pid)) return;
        var handle = OpenProcess(ProcessSynchronize, false, pid);
        if (handle != IntPtr.Zero)
        {
            WaitForSingleObject(handle, unchecked((int)0xFFFFFFFF));
            CloseHandle(handle);
        }
        if (ReadMarker() is not { } marker) return;
        // GetSystemMetrics(SM_SHUTTINGDOWN) is nonzero while Windows shuts down or signs out; then the next start
        // takes over the still-hidden taskbar instead of blinking it.
        if ((GetSystemMetrics(SmShuttingDown) & 1) == 0)
        {
            foreach (var tray in ExplorerTrays()) ShowWindow(tray, SwShowNA);
            var main = MainTray();
            if (main != IntPtr.Zero) SetAutohide(main, marker.AutohideWas);
            ClearMarker();
        }
    }

    // ---- Win32 ----

    [StructLayout(LayoutKind.Sequential)]
    private struct APPBARDATA
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uCallbackMessage;
        public uint uEdge;
        public RECT rc;
        public IntPtr lParam;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    private delegate void WinEventProc(IntPtr hook, uint evt, IntPtr hwnd, int obj, int child, uint thread, uint time);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string className, string? windowName);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr handle, out uint pid);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr handle, int command);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr handle);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr handle);
    [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr handle);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr handle, out RECT rect);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr handle, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr parameter);
    [DllImport("user32.dll")] private static extern int SystemParametersInfoW(uint action, uint param, ref RECT rect, uint update);
    private delegate bool EnumWindowsProc(IntPtr handle, IntPtr parameter);
    [DllImport("shell32.dll")] private static extern IntPtr SHAppBarMessage(uint message, ref APPBARDATA data);
    [DllImport("user32.dll")] private static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr module, WinEventProc callback, uint pid, uint flags, uint context);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(IntPtr hook);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr handle, StringBuilder name, int capacity);
    [DllImport("user32.dll")] private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] private static extern int WaitForSingleObject(IntPtr handle, int milliseconds);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(uint index);
}
