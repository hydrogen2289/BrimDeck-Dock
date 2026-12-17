using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using BrimDeck.Core;
using Microsoft.Win32.SafeHandles;

namespace BrimDeck;

// On fast displays a skipped CompositionTarget.Rendering paint can also cost the
// next refresh. Pace just the notification windows from one high-resolution timer
// while they move. All visual work, including adding/removing steps, stays on the UI thread.
internal sealed class NoticeFrameClock
{
    [ThreadStatic] private static NoticeFrameClock? _active;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly List<(UIElement Element, Func<double, bool> Step)> _steps = [];
    private readonly Action _tick;
    private int _pending;
    private volatile bool _stopped;

    private NoticeFrameClock() => _tick = Tick;

    internal static void Start(UIElement element, Func<double, bool> step)
    {
        if (_active is null && Motion.FrameRate <= IslandNotice.FrameLimit)
        {
            Motion.Start(element, step);
            return;
        }
        var loop = _active ??= new NoticeFrameClock();
        foreach (var entry in loop._steps)
            if (entry.Element == element) return;
        loop._steps.Add((element, step));
        if (loop._steps.Count == 1) ThreadPool.QueueUserWorkItem(loop.Run);
    }

    private void Tick()
    {
        try
        {
            double now = Eased.Now;
            for (int i = _steps.Count - 1; i >= 0; i--)
            {
                var (element, step) = _steps[i];
                bool more = false;
                try { more = step(element.IsVisible ? now : now + 1000); }
                finally { if (!more) _steps.RemoveAt(i); }
            }
        }
        finally
        {
            if (_steps.Count == 0) { _active = null; _stopped = true; }
            Volatile.Write(ref _pending, 0);
        }
    }

    private void Run(object? state)
    {
        const uint highResolution = 2, modifyAndWait = 0x100002;
        using var timer = CreateWaitableTimerExW(0, 0, highResolution, modifyAndWait);
        double due = Eased.Now;
        // Sleep between deadlines. Keep at most one dispatch outstanding across all
        // monitors, even during a nested render or when the UI thread is blocked.
        while (!_stopped && !_dispatcher.HasShutdownStarted)
        {
            due = Next(due, Eased.Now);
            long delay = -Math.Max(1, (long)((due - Eased.Now) * TimeSpan.TicksPerSecond));
            if (timer.IsInvalid || !SetWaitableTimer(timer, ref delay, 0, 0, 0, false)
                || WaitForSingleObject(timer, 1000) != 0)
            {
                _dispatcher.BeginInvoke(() =>
                {
                    if (_active != this) return;
                    _active = null;
                    foreach (var (element, step) in _steps) Motion.Start(element, step);
                });
                return;
            }
            if (Interlocked.Exchange(ref _pending, 1) == 0 && !_stopped)
                _dispatcher.BeginInvoke(DispatcherPriority.Render, _tick);
        }
    }

    internal static double Next(double last, double now)
    {
        const double period = 1.0 / IslandNotice.FrameLimit;
        return now >= last + period ? now + period : last + period;
    }

    [DllImport("kernel32.dll")]
    private static extern SafeWaitHandle CreateWaitableTimerExW(nint attributes, nint name, uint flags, uint access);
    [DllImport("kernel32.dll")]
    private static extern bool SetWaitableTimer(SafeWaitHandle timer, ref long due, int period, nint callback, nint context, bool resume);
    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(SafeWaitHandle handle, uint milliseconds);
}
