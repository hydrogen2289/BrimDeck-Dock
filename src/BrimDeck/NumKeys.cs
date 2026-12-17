using System.Runtime.InteropServices;
using BrimDeck.Native;

namespace BrimDeck;

// Win+1 to Win+9 for the dock's applications, in the dock's order (with Shift, a new window), as PixelPerch's
// numkeys.rs does. Windows' own taskbar keeps these keys even while hidden and counts by its own order, so a
// low-level keyboard hook takes them first: every other key passes straight through, and with the dock off the hook
// is not installed at all.
//
// The hook runs on the UI thread, whose message loop dispatches its callbacks; the activation itself goes through
// the same path a click on a dock cell uses.
internal static class NumKeys
{
    private const int WhKeyboardLl = 13;
    private const uint VkLWin = 0x5B, VkRWin = 0x5C;
    private const int llkhfUp = 0x80;

    private static IntPtr _hook;
    private static Func<IReadOnlyList<DockLaunchable>>? _apps;
    private static readonly LowLevelProc Procedure = Procedure_;

    internal delegate bool KeyAction(int index, bool shift);

    // One application of the dock, in dock order, for a Win+number to reach.
    internal sealed record DockLaunchable(string Target, bool Running, bool Foreground, IReadOnlyList<nint> Windows);

    // Installs the hook; `apps` returns the dock's applications in dock order (0-based), `act` performs the switch.
    // No-op when already installed.
    internal static void Install(Func<IReadOnlyList<DockLaunchable>> apps)
    {
        if (_hook != IntPtr.Zero) return;
        _apps = apps;
        _hook = SetWindowsHookEx(WhKeyboardLl, Procedure, GetModuleHandle(null), 0);
    }

    internal static void Uninstall()
    {
        if (_hook == IntPtr.Zero) return;
        UnhookWindowsHookEx(_hook);
        _hook = IntPtr.Zero;
        _apps = null;
    }

    private static IntPtr Procedure_(int code, IntPtr wParam, IntPtr lParam)
    {
        long key = wParam.ToInt64();
        if (code >= 0 && key is 0x30 or >= 0x31 and <= 0x39 && WinDown())
        {
            var info = Marshal.PtrToStructure<Kbd>(lParam);
            if ((info.Flags & llkhfUp) == 0)
            {
                bool shift = GetAsyncKeyState(0x10) < 0;
                int index = key switch { 0x30 => 9, _ => (int)(key - 0x31) }; // 0 is the tenth.
                if (Switch(index, shift)) return new IntPtr(1);
            }
        }
        return CallNextHookEx(_hook, code, wParam, lParam);
    }

    private static bool Switch(int index, bool shift)
    {
        var apps = _apps?.Invoke();
        if (apps is null || index < 0 || index >= apps.Count) return false;
        var app = apps[index];
        if (!app.Running)
        {
            if (!shift) DockWindows.Launch(app.Target);
            return true;
        }
        if (shift || app.Windows.Count == 0) { DockWindows.Launch(app.Target); return true; }
        if (app.Windows.Count == 1)
        {
            if (app.Foreground) DockWindows.Minimize(app.Windows[0]);
            else DockWindows.Activate(app.Windows[0]);
            return true;
        }
        // Several windows: the foreground one yields to the next in Z-order (most recent first, wrap around).
        IntPtr foreground = DockWindows.ForegroundWindow();
        int at = 0;
        for (int i = 0; i < app.Windows.Count; i++) if (app.Windows[i] == foreground) at = i;
        var target = app.Windows[(at + 1) % app.Windows.Count];
        if (target == foreground) DockWindows.Minimize(target);
        else DockWindows.Activate(target);
        return true;
    }

    private static bool WinDown() => GetAsyncKeyState(VkLWin) < 0 || GetAsyncKeyState(VkRWin) < 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct Kbd
    {
        public uint Vk, Scan, Flags, Time;
        public nint Extra;
    }

    private delegate IntPtr LowLevelProc(int code, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")] private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelProc procedure, IntPtr module, uint thread);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? name);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(uint key);
}
