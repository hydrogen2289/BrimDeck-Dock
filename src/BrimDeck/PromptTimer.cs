using System.Windows.Threading;

namespace BrimDeck;

// A repeating timer for anything the user watches or waits on, used like DispatcherTimer. DispatcherTimer rides on
// WM_TIMER, which Windows generates only when the message queue is otherwise empty; while the cursor moved, its ticks
// here arrived up to 3.5 s late. This timer counts on a thread of its own (PromptClock) and delivers each tick as an ordinary
// posted dispatcher operation. Low-frequency work that can run a little late stays on DispatcherTimer.
internal sealed class PromptTimer
{
    private readonly Dispatcher _dispatcher;
    private readonly Action _tick;
    private object? _timer;
    private TimeSpan _interval;
    private int _generation, _pending;

    public PromptTimer(Dispatcher dispatcher, Action tick) { _dispatcher = dispatcher; _tick = tick; }
    public bool IsEnabled { get; private set; }
    // Changing the interval of a running timer keeps it running; the new interval counts from now.
    public TimeSpan Interval
    {
        get => _interval;
        set
        {
            if (_interval == value) return;
            _interval = value;
            if (IsEnabled && _timer is not null) PromptClock.Change(_timer, Period);
        }
    }
    private TimeSpan Period => _interval > TimeSpan.Zero ? _interval : TimeSpan.FromMilliseconds(1);

    public void Start()
    {
        Stop();
        int generation = _generation; IsEnabled = true;
        // Cached once per Start() so every timer tick dispatches without allocating a new Action closure.
        Action deliver = () =>
        {
            Volatile.Write(ref _pending, 0);
            // A later Start or Stop supersedes this tick even if it was already posted.
            if (generation == _generation && IsEnabled) _tick();
        };
        _timer = PromptClock.Add(Period, () =>
        {
            // At most one tick waits on the dispatcher; a busy UI thread gets one catch-up tick, not a backlog.
            if (Interlocked.Exchange(ref _pending, 1) == 1) return;
            _dispatcher.BeginInvoke(DispatcherPriority.Normal, deliver);
        });
    }

    public void Stop()
    {
        _generation++; IsEnabled = false;
        if (_timer is not null) { PromptClock.Remove(_timer); _timer = null; }
    }
}

// The thread the prompt timers count on. System.Threading.Timer fires on the thread pool: each tick woke the runtime's timer
// thread, which woke a pool worker, which posted to the UI thread, and a worker spins for a while before it sleeps again. With
// the row clock ticking 60 times a second that kept the pool at two to five percent of a core and the timer thread at half a
// percent (2026-12-10). Here one thread sleeps on a waitable timer until the next tick is due and posts it itself. The timer is
// a high-resolution one where Windows has it (10 1803 and later), so a tick comes when it is due, not on the system's next
// 15.6 ms beat, without raising the system's timer rate.
internal static class PromptClock
{
    private sealed class Entry { public long Due, Period; public Action Fire = null!; }
    private static readonly object Gate = new();
    private static readonly List<Entry> Entries = [];
    private static Thread? _thread;
    private static IntPtr _timer, _wake;

    public static object Add(TimeSpan period, Action fire)
    {
        long ticks = Ticks(period);
        var entry = new Entry { Period = ticks, Due = System.Diagnostics.Stopwatch.GetTimestamp() + ticks, Fire = fire };
        lock (Gate)
        {
            Entries.Add(entry);
            if (_thread is null)
            {
                _wake = CreateEvent(IntPtr.Zero, false, false, null);
                _timer = CreateWaitableTimerEx(IntPtr.Zero, null, 2 /* CREATE_WAITABLE_TIMER_HIGH_RESOLUTION */, 0x1F0003);
                if (_timer == IntPtr.Zero) _timer = CreateWaitableTimerEx(IntPtr.Zero, null, 0, 0x1F0003);
                _thread = new Thread(Run) { IsBackground = true, Name = "BrimDeck clock" };
                _thread.Start();
            }
        }
        SetEvent(_wake);
        return entry;
    }

    public static void Change(object timer, TimeSpan period)
    {
        if (timer is not Entry entry) return;
        long ticks = Ticks(period);
        lock (Gate) { entry.Period = ticks; entry.Due = System.Diagnostics.Stopwatch.GetTimestamp() + ticks; }
        SetEvent(_wake);
    }

    public static void Remove(object timer)
    {
        if (timer is not Entry entry) return;
        lock (Gate) Entries.Remove(entry);
    }

    private static long Ticks(TimeSpan period) => Math.Max(1, (long)(period.TotalSeconds * System.Diagnostics.Stopwatch.Frequency));

    private static unsafe void Run()
    {
        var due = new List<Entry>();
        IntPtr* handles = stackalloc IntPtr[2];
        handles[0] = _wake; handles[1] = _timer;
        while (true)
        {
            long now = System.Diagnostics.Stopwatch.GetTimestamp(), next = long.MaxValue;
            due.Clear();
            lock (Gate)
            {
                foreach (var entry in Entries)
                {
                    if (entry.Due <= now)
                    {
                        due.Add(entry);
                        // The next tick keeps the beat; one that would already be late starts a new beat from now.
                        entry.Due += entry.Period;
                        if (entry.Due <= now) entry.Due = now + entry.Period;
                    }
                    if (entry.Due < next) next = entry.Due;
                }
            }
            foreach (var entry in due)
            {
                try { entry.Fire(); } catch { }
            }
            if (next == long.MaxValue) CancelWaitableTimer(_timer);
            else
            {
                long wait = (next - System.Diagnostics.Stopwatch.GetTimestamp()) * 10_000_000 / System.Diagnostics.Stopwatch.Frequency;
                long relative = -Math.Max(1, wait);
                SetWaitableTimer(_timer, ref relative, 0, IntPtr.Zero, IntPtr.Zero, false);
            }
            WaitForMultipleObjects(2, handles, false, 0xFFFFFFFF);
        }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)] private static extern IntPtr CreateEvent(IntPtr attributes, bool manual, bool initial, string? name);
    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "CreateWaitableTimerExW", CharSet = System.Runtime.InteropServices.CharSet.Unicode)] private static extern IntPtr CreateWaitableTimerEx(IntPtr attributes, string? name, uint flags, uint access);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern bool SetWaitableTimer(IntPtr timer, ref long due, int period, IntPtr routine, IntPtr argument, bool resume);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern bool CancelWaitableTimer(IntPtr timer);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern bool SetEvent(IntPtr handle);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern unsafe uint WaitForMultipleObjects(uint count, IntPtr* handles, bool all, uint milliseconds);
}
