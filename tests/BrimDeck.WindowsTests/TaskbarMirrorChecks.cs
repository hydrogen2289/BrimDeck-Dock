using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using BrimDeck.Native;

// A real band-16 lens over a transparent test panel. Only the covering rectangle is simulated.
internal static class TaskbarMirrorChecks
{
    public static void Run(Action<string, bool> check)
    {
        var window = new Window { Width = 96, Height = 48, Left = 90, Top = 90, ShowActivated = false,
            ShowInTaskbar = false, WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent };
        try
        {
            window.Show();
            var panel = new WindowInteropHelper(window).Handle;
            var area = new Rect(window.PointToScreen(new Point(4, 4)), new Size(48, 20));
            bool covered = true;
            int checks = 0;
            using var mirror = new TaskbarMirror(() => area, r => r, () => true, () => { }, () => panel,
                (_, r) => { checks++; return covered ? r : null; }, (_, _) => false, (_, _, _, _) => false);
            mirror.Check();
            if (!mirror.Available) { Console.WriteLine("EXCLUDED: window bands unavailable."); return; }
            // Only manipulate a lens created by this thread, even with BrimDeck running alongside the tests.
            nint lens = 0;
            while ((lens = FindWindowEx(0, lens, "BrimDeckTaskbarMirror", null)) != 0)
                if (GetWindowThreadProcessId(lens, out _) == GetCurrentThreadId()) break;
            check("mirror: visible over the covered part", lens != 0 && IsWindowVisible(lens));
            if (lens == 0) return;
            ShowWindow(lens, 0);
            check("mirror: test hid the window", !IsWindowVisible(lens));
            mirror.Check();
            check("mirror: restored after hiding with unchanged coverage", IsWindowVisible(lens));
            int x = (int)area.Left, y = (int)area.Top;
            check("mirror: test displaced the window", SetWindowPos(lens, 0, x, y + 24, 0, 0, 0x15)
                && GetWindowRect(lens, out var moved) && moved.Top == y + 24);
            mirror.Check();
            check("mirror: corrected displacement with unchanged coverage", GetWindowRect(lens, out var back) && back.Top == y);

            covered = false;
            mirror.AfterHotkey(200);
            Drain();
            check("mirror: activating panel uncovered it", !IsWindowVisible(lens));
            covered = true;
            Wait(300);
            check("mirror: caught returning cover without a foreground event", IsWindowVisible(lens));
            covered = false;
            mirror.Check();
            checks = 0;
            mirror.AfterHotkey(0);
            mirror.AfterHotkey(0);
            Drain();
            check("mirror: rapid key presses share a layout check", checks == 1);
            Wait(300);
            check("mirror: one follow-up when animations are off", checks == 2);
        }
        finally { window.Close(); }
    }

    private static void Drain() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Loaded);
    private static void Wait(int milliseconds)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(milliseconds) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern nint FindWindowEx(nint parent, nint after, string name, string? title);
    [DllImport("kernel32")] private static extern uint GetCurrentThreadId();
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    [DllImport("user32")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32")] private static extern bool ShowWindow(nint window, int command);
    [DllImport("user32")] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32")] private static extern bool GetWindowRect(nint window, out RECT rect);
}
