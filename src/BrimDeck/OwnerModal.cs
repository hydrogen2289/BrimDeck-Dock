using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace BrimDeck;

// A dialog that blocks only the window it belongs to. Window.ShowDialog disables every visible window of the thread, so a dialog
// over the settings would also stop the island from expanding or collapsing. ShowModal still shows the dialog through ShowDialog
// (DialogResult and the wait for it work as before), then enables again the windows that ShowDialog disabled, except the owner
// and the owner's owners. Closing the dialog enables all of them, as ShowDialog does.
internal static class OwnerModal
{
    // The dialogs open through ShowModal. A dialog under a newer dialog stays disabled until the newer one closes.
    private static readonly HashSet<IntPtr> Open = [];

    public static bool? ShowModal(this Window dialog)
    {
        IntPtr owner = dialog.Owner is { } window ? new WindowInteropHelper(window).Handle : new WindowInteropHelper(dialog).Owner;
        if (owner == IntPtr.Zero) owner = GetActiveWindow();
        // Without an owner the dialog blocks every window, as ShowDialog does.
        var others = owner == IntPtr.Zero ? [] : Others(owner);
        IntPtr self = IntPtr.Zero;
        // ShowDialog disables the windows before it shows the dialog, then waits for it in a dispatcher loop of its own, which runs
        // this first.
        dialog.Dispatcher.InvokeAsync(() =>
        {
            if (!dialog.IsVisible) return;
            self = new WindowInteropHelper(dialog).Handle;
            Open.Add(self);
            foreach (var handle in others) if (IsWindow(handle)) EnableWindow(handle, true);
        }, DispatcherPriority.Send);
        try { return dialog.ShowDialog(); }
        finally { Open.Remove(self); }
    }

    // The windows ShowDialog will disable (visible and enabled, on this thread) that the dialog does not block.
    private static List<IntPtr> Others(IntPtr owner)
    {
        var blocked = new HashSet<IntPtr>();
        for (var handle = owner; handle != IntPtr.Zero && blocked.Add(handle); handle = GetWindow(handle, GwOwner)) { }
        var others = new List<IntPtr>();
        EnumThreadWindows(GetCurrentThreadId(), (handle, _) =>
        {
            if (IsWindowVisible(handle) && IsWindowEnabled(handle) && !blocked.Contains(handle) && !Open.Contains(handle)) others.Add(handle);
            return true;
        }, IntPtr.Zero);
        return others;
    }

    private const uint GwOwner = 4;
    private delegate bool EnumWindowsProc(IntPtr handle, IntPtr parameter);
    [DllImport("user32")] private static extern bool EnumThreadWindows(uint thread, EnumWindowsProc callback, IntPtr parameter);
    [DllImport("kernel32")] private static extern uint GetCurrentThreadId();
    [DllImport("user32")] private static extern IntPtr GetActiveWindow();
    [DllImport("user32")] private static extern IntPtr GetWindow(IntPtr handle, uint command);
    [DllImport("user32")] private static extern bool IsWindow(IntPtr handle);
    [DllImport("user32")] private static extern bool IsWindowVisible(IntPtr handle);
    [DllImport("user32")] private static extern bool IsWindowEnabled(IntPtr handle);
    [DllImport("user32")] private static extern bool EnableWindow(IntPtr handle, bool enable);
}
