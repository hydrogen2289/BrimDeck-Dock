using System.Runtime.InteropServices;

namespace BrimDeck.Native;

// The Win32 keyboard focus of the UI thread, for a panel that does not activate (WS_EX_NOACTIVATE). WPF gives an element of such a
// window the keyboard only while some window of the thread already has the Win32 focus: for these windows
// HwndKeyboardInputProvider.AcquireFocus does not call SetFocus, it only checks that GetFocus is not zero. A panel in front whose
// thread holds no focus therefore refuses every box clicked in it, and Activate does nothing for a window already in front (issue
// 326: the to-do box could not be typed in, however often it was clicked).
internal static class ThreadFocus
{
    // The window of this thread that has the keyboard; zero when none has it.
    public static IntPtr Current => GetFocus();

    // Gives window the keyboard when it is in front and no window of this thread has it. Whether it did. Nothing changes otherwise:
    // a panel not in front is not made active, and the keyboard is not taken from another window of this thread.
    public static bool Restore(IntPtr window)
    {
        if (window == IntPtr.Zero || GetForegroundWindow() != window || GetFocus() != IntPtr.Zero) return false;
        SetFocus(window);
        return GetFocus() == window;
    }

    [DllImport("user32")] private static extern IntPtr GetFocus();
    [DllImport("user32")] private static extern IntPtr SetFocus(IntPtr window);
    [DllImport("user32")] private static extern IntPtr GetForegroundWindow();
}
