using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;

namespace BrimDeck.Native;

// Observe presses only while a popup or open panel needs it. Always pass input through to its
// destination, including windows owned by another process. Concurrent observers share one STA
// hook thread; disposing the last active observer shuts that thread down cleanly.
internal sealed class PointerPressObserver : IDisposable
{
    private readonly Entry _entry;
    private readonly Dispatcher? _hookDispatcher;
    private int _disposed;

    public PointerPressObserver(Dispatcher dispatcher, Action<Point> pressed)
    {
        _entry = new Entry(dispatcher, pressed);
        _hookDispatcher = SharedHook.Add(_entry);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_hookDispatcher is not null) SharedHook.Remove(_entry);
    }

    private sealed class Entry(Dispatcher dispatcher, Action<Point> pressed)
    {
        public readonly Dispatcher Dispatcher = dispatcher;
        public readonly Action<Point> Pressed = pressed;
    }

    private static class SharedHook
    {
        private static readonly object Gate = new();
        private static readonly List<Entry> List = [];
        // Immutable snapshot read lock-free inside the low-level mouse hook callback.
        private static Entry[] s_snapshot = [];
        private static HookThread? s_current;

        public static Dispatcher Add(Entry entry)
        {
            lock (Gate)
            {
                s_current ??= new HookThread();
                List.Add(entry);
                Volatile.Write(ref s_snapshot, [.. List]);
                return s_current.Dispatcher;
            }
        }

        public static void Remove(Entry entry)
        {
            HookThread? shutting = null;
            lock (Gate)
            {
                if (!List.Remove(entry)) return;
                Volatile.Write(ref s_snapshot, List.Count == 0 ? [] : [.. List]);
                if (List.Count == 0) { shutting = s_current; s_current = null; }
            }
            shutting?.Shutdown();
        }

        // A popup can remain alive through its closing animation while OLE starts on the UI thread.
        // Hooks installed there would stall global mouse input whenever OLE or SendInput waits.
        // Each active lifetime owns its own STA pump and low-level hook handle, shared by all
        // concurrent observers and torn down cleanly when the last observer disposes.
        private sealed class HookThread
        {
            private nint _hook;
            private readonly HookProc _callback;
            private volatile bool _stopped;
            public Dispatcher Dispatcher { get; private set; } = null!;

            public HookThread()
            {
                _callback = OnHook;
                using var ready = new ManualResetEventSlim();
                var thread = new Thread(() =>
                {
                    Dispatcher = Dispatcher.CurrentDispatcher;
                    _hook = SetWindowsHookEx(14, _callback, GetModuleHandle(null), 0);
                    ready.Set();
                    try { Dispatcher.Run(); }
                    finally { if (_hook != 0) { UnhookWindowsHookEx(_hook); _hook = 0; } }
                }) { IsBackground = true, Name = "BrimDeck popup input" };
                thread.SetApartmentState(ApartmentState.STA);
                thread.Start();
                ready.Wait();
            }

            public void Shutdown()
            {
                _stopped = true;
                if (!Dispatcher.HasShutdownStarted)
                    Dispatcher.BeginInvokeShutdown(DispatcherPriority.Send);
            }

            private nint OnHook(int code, nint message, nint data)
            {
                if (!_stopped && code >= 0 && message.ToInt32() is 0x0201 or 0x0204 or 0x0207 or 0x020B)
                {
                    var listeners = Volatile.Read(ref s_snapshot);
                    if (listeners.Length > 0)
                    {
                        var point = Marshal.PtrToStructure<POINT>(data);
                        var pt = new Point(point.X, point.Y);
                        for (int i = 0; i < listeners.Length; i++)
                        {
                            var entry = listeners[i];
                            if (!entry.Dispatcher.HasShutdownStarted)
                                entry.Dispatcher.BeginInvoke(DispatcherPriority.Input, () => entry.Pressed(pt));
                        }
                    }
                }
                return CallNextHookEx(_hook, code, message, data);
            }
        }
    }

    private delegate nint HookProc(int code, nint message, nint data);
    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [DllImport("user32", SetLastError = true)] private static extern nint SetWindowsHookEx(int id, HookProc callback, nint module, uint thread);
    [DllImport("user32")] private static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32")] private static extern nint CallNextHookEx(nint hook, int code, nint message, nint data);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandle(string? name);
}
