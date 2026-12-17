using BrimDeck.Core;

namespace BrimDeck.Native;

// Event-driven HID listener thread shared by HidppEvents and PushEvents: stays completely asleep on WaitForMultipleObjects
// with its wake event (zero periodic wakeups), starts no thread when there is nothing to watch, exits its thread as soon as
// the watched list becomes empty, and disposes its kernel event only once no worker thread holds a reference.
internal sealed class HidEventLoop<TItem, TTag>(
    string threadName,
    Func<TItem, TItem, bool> sameItem,
    Action<IReadOnlyList<TItem>, List<(HidDevice Device, TTag Tag)>> openItems,
    Action<TTag, byte[]> onReport,
    Action? onStopped = null) : IDisposable
{
    private readonly object _gate = new();
    private readonly AutoResetEvent _changed = new(false);
    private IReadOnlyList<TItem> _wanted = [];
    private bool _dirty, _stopped = true, _disposed;
    private Thread? _thread;
    private int _activeThreads;

    public void Watch(IReadOnlyList<TItem> items)
    {
        lock (_gate)
        {
            if (_disposed) return;
            bool same = Same(items, _wanted);
            if (items.Count == 0)
            {
                _wanted = [];
                if (_thread is null) return;
                _stopped = true; _dirty = true;
                _changed.Set();
                return;
            }
            _stopped = false;
            if (!same) { _wanted = items; _dirty = true; }
            if (_thread is null)
            {
                _activeThreads++;
                _thread = new Thread(Run) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = threadName };
                _thread.Start();
            }
            else if (!same || _dirty) _changed.Set();
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _stopped = true; _wanted = []; _dirty = true;
            if (_thread is not null) _changed.Set();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true; _stopped = true; _wanted = []; _dirty = true;
            if (_activeThreads > 0) _changed.Set();
            else _changed.Dispose();
        }
    }

    private bool Same(IReadOnlyList<TItem> a, IReadOnlyList<TItem> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++) if (!sameItem(a[i], b[i])) return false;
        return true;
    }

    private void Run()
    {
        var open = new List<(HidDevice Device, TTag Tag)>();
        var devices = new List<HidDevice>();
        bool addedRef = false;
        var waitHandle = _changed.SafeWaitHandle;
        try
        {
            waitHandle.DangerousAddRef(ref addedRef);
            IntPtr wake = waitHandle.DangerousGetHandle();
            while (true)
            {
                IReadOnlyList<TItem>? reopen = null;
                lock (_gate)
                {
                    if (_stopped || _wanted.Count == 0)
                    {
                        if (ReferenceEquals(_thread, Thread.CurrentThread)) _thread = null;
                        onStopped?.Invoke();
                        return;
                    }
                    if (_dirty) { _dirty = false; reopen = _wanted; }
                }
                if (reopen is not null)
                {
                    Close(open, devices);
                    openItems(reopen, open);
                    for (int i = 0; i < open.Count; i++) devices.Add(open[i].Device);
                }
                if (devices.Count == 0)
                {
                    // All wanted handles failed to open (e.g. driver still starting): wait for a change or retry after 5s.
                    if (!_changed.WaitOne(5000)) lock (_gate) _dirty = true;
                    continue;
                }
                HidDevice? from;
                byte[]? data;
                // A receiver pulled out fails its read: it is dropped until the reader's next pass lists the groups again.
                try { from = Hid.ReadAny(devices, wake, Timeout.Infinite, out data); }
                catch { Close(open, devices); lock (_gate) _dirty = true; _changed.WaitOne(1000); continue; }
                if (from is null || data is null) continue;
                for (int i = 0; i < open.Count; i++)
                {
                    if (open[i].Device != from) continue;
                    try { onReport(open[i].Tag, data); } catch { }
                    break;
                }
            }
        }
        finally
        {
            Close(open, devices);
            if (addedRef) waitHandle.DangerousRelease();
            lock (_gate)
            {
                if (ReferenceEquals(_thread, Thread.CurrentThread)) _thread = null;
                if (--_activeThreads == 0 && _disposed) _changed.Dispose();
            }
        }
    }

    private static void Close(List<(HidDevice Device, TTag Tag)> open, List<HidDevice> devices)
    {
        foreach (var (device, _) in open) { try { device.Dispose(); } catch { } }
        open.Clear(); devices.Clear();
    }
}

// Keeps the HID++ collections of the Logitech receivers and cabled devices open while the battery readers run, and hands on
// every report a receiver or device sends unasked: a battery event (0x1004 or 0x1000 event 0, sent when the level or the
// charging changes: a cable put in shows within a second) and a link made or lost (0x41). This is how Solaar, the Linux driver
// and OpenLogi follow Logitech devices; the readings themselves stay with the reader (HidBatteries), which takes the reports
// on its own thread. Handles of its own: a receiver sends every report to every handle open on it, so the reader's requests
// and this listening do not meet. A receiver whose wireless notices are off has them turned on (Hidpp.NotificationFlags), as
// OpenLogi and Solaar do, its other flags left as they were; nothing else is ever written.
internal sealed class HidppEvents : IDisposable
{
    // One receiver or cabled device: its group key (HidBatteries.GroupKey), its long collection and its short one, if any.
    public sealed record Group(string Key, HidInfo Long, HidInfo? Short, bool Receiver);

    private readonly HidEventLoop<Group, string> _loop;

    public HidppEvents(Action<string, byte[]> received)
        => _loop = new("BrimDeck HID++ events",
            (a, b) => a.Long.Path == b.Long.Path && a.Short?.Path == b.Short?.Path,
            OpenAll,
            received);

    // The groups to listen to, from the reader's latest pass; the same set again changes nothing.
    public void Watch(IReadOnlyList<Group> groups) => _loop.Watch(groups);
    public void Stop() => _loop.Stop();
    public void Dispose() => _loop.Dispose();

    private static void OpenAll(IReadOnlyList<Group> groups, List<(HidDevice Device, string Tag)> open)
    {
        foreach (var group in groups) Open(group, open);
    }

    private static void Open(Group group, List<(HidDevice, string)> open)
    {
        HidDevice longDevice;
        try { longDevice = new HidDevice(group.Long); }
        catch { return; }
        open.Add((longDevice, group.Key));
        HidDevice? shortDevice = null;
        if (group.Short is not null) try { shortDevice = new HidDevice(group.Short); open.Add((shortDevice, group.Key)); } catch { }
        if (group.Receiver && shortDevice is not null) EnableNotices([longDevice, shortDevice], shortDevice);
    }

    // Register 0x00 read, and written back with the wireless bit only if it was off.
    private static void EnableNotices(IList<HidDevice> devices, HidDevice shortDevice)
    {
        try
        {
            var flags = Hid.Transact<byte[]>(devices, () => shortDevice.Write(Hidpp.RegisterRequest(0xFF, Hidpp.NotificationFlags)), Hidpp.Flags, 500);
            if (flags is null || (flags[1] & Hidpp.WirelessNotifications) != 0) return;
            Hid.Transact<object>(devices, () => shortDevice.Write(Hidpp.RegisterWrite(0xFF, Hidpp.NotificationFlags, flags[0], (byte)(flags[1] | Hidpp.WirelessNotifications), flags[2])),
                report => report.Length >= 4 && report[1] == 0xFF && report[2] is 0x80 or 0x8F ? report : null, 500);
        }
        catch { }
    }
}
