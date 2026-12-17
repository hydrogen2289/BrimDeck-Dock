using BrimDeck.Core;

namespace BrimDeck.Native;

// Reads the Corsair receivers (Core's Corsair: the Dark Core RGB Pro SE, the Virtuoso SE and XT) on a thread of its own at
// below normal priority: their answer can take six seconds and is asked twice, which would hold every other device's reading
// if the battery worker (HidBatteries) waited for it. Each receiver is read at most once every DevicePolling.Slow, and at once
// when it arrives or the worker reads everything again (ReadNow); a reading is handed back to the worker, which lists it. A
// device read before is asked on the timer only once it has been used since it was last asked (DeviceUse). A
// receiver that does not answer keeps the last reading it gave, asleep (it cannot tell a resting device from one switched
// off). Only get-property requests are sent. Handles of its own.
internal sealed class CorsairReader(Action<string, DeviceBattery> received) : IDisposable
{
    private readonly object _gate = new();
    private readonly AutoResetEvent _wake = new(false);
    private IReadOnlyList<HidInfo> _wanted = [];
    // _atOnce: the next read asks every device whatever its use (one came, the computer woke).
    private bool _stopped = true, _now, _atOnce, _disposed;
    private Thread? _thread;
    private int _activeThreads;
    // The reader's own: each device's last reading, by its key.
    private readonly Dictionary<string, DeviceBattery> _last = [];

    // The receivers' vendor collections, from the worker's latest pass. One that was not there before is read at once.
    public void Watch(IReadOnlyList<HidInfo> collections)
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (collections.Count == 0)
            {
                _wanted = [];
                if (_thread is null) return;
                _stopped = true;
                _wake.Set();
                return;
            }
            bool added = collections.Any(info => _wanted.All(known => known.Path != info.Path));
            if (added) _now = _atOnce = true;
            _wanted = collections; _stopped = false;
            if (_thread is null)
            {
                _activeThreads++;
                _thread = new Thread(Run) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "BrimDeck Corsair batteries" };
                _thread.Start();
            }
            else if (added) _wake.Set();
        }
    }

    // atOnce: every device whatever its use; otherwise the devices used since they were last asked (DeviceUse).
    public void ReadNow(bool atOnce)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _now = true;
            if (atOnce) _atOnce = true;
            if (_thread is not null) _wake.Set();
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _stopped = true; _wanted = [];
            if (_thread is not null) _wake.Set();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true; _stopped = true; _wanted = [];
            if (_activeThreads > 0) _wake.Set();
            else _wake.Dispose();
        }
    }

    private void Run()
    {
        long at = DeviceAsk.Never;
        try
        {
            while (true)
            {
                IReadOnlyList<HidInfo> wanted;
                bool atOnce;
                lock (_gate)
                {
                    if (_stopped || _wanted.Count == 0)
                    {
                        if (ReferenceEquals(_thread, Thread.CurrentThread)) _thread = null;
                        _last.Clear();
                        return;
                    }
                    bool due = _now || DevicePolling.Slow.Due(at);
                    wanted = due ? _wanted : [];
                    atOnce = due && _atOnce;
                    if (due) _now = _atOnce = false;
                }
                if (wanted.Count > 0)
                {
                    at = Environment.TickCount64;
                    var round = new HashSet<string>();
                    foreach (var group in wanted.GroupBy(info => info.Group))
                    {
                        if (Corsair.Find(group.First().Vendor, group.First().Product) is not { } model) continue;
                        var first = group.First();
                        // A headset's receiver and its cable share the key (the receiver's product), so they are one device.
                        string key = $"corsair:{first.Vendor:X4}:{(model.Receiver >= 0 ? model.Receiver : model.Product):X4}";
                        // Read before and not used since it was last asked: sent nothing, its reading standing with the worker.
                        if (_last.ContainsKey(key) && DeviceUses.Of(model.Kind) is not null)
                        {
                            string? physical = DeviceUse.Of(first.Path);
                            if (atOnce) DeviceUse.Asked(physical, InputFrom.Any, "corsair");
                            else if (!DeviceUse.Due(physical, InputFrom.Any, "corsair")) { round.Add(key); continue; }
                        }
                        DeviceBattery? device = null;
                        try
                        {
                            if (Read(model, [.. group.OrderBy(info => Corsair.Collection(info.UsagePage) && info.Usage == 0x0001 ? 0 : 1)]) is { } battery)
                                device = new DeviceBattery(key, first.ProductName.Length > 0 ? first.ProductName : model.Name, model.Kind, DeviceSource.Hid, battery.Percent)
                                    { Charging = battery.Charging, Hardware = Devices.Hardware(first.Vendor, first.Product) };
                        }
                        catch { }
                        device ??= _last.TryGetValue(key, out var last) ? last with { Charging = false, Asleep = true, Hardware = Devices.Hardware(first.Vendor, first.Product) } : null;
                        if (device is null) continue;
                        // A headset answering on its receiver and its cable in one round is one device: the reading that charges wins,
                        // and one that answered beats one asleep.
                        if (!round.Add(key) && _last.TryGetValue(key, out var kept) && (device.Asleep || kept.Charging && !kept.Asleep && !device.Charging)) continue;
                        _last[key] = device;
                        try { received(key, device); } catch { }
                    }
                    foreach (var gone in _last.Keys.Where(key => !round.Contains(key)).ToList()) _last.Remove(gone);
                }
                long wait = Math.Max(500L, DevicePolling.Slow.Left(at));
                _wake.WaitOne((int)Math.Min(wait, int.MaxValue));
            }
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_thread, Thread.CurrentThread)) _thread = null;
                if (--_activeThreads == 0 && _disposed) _wake.Dispose();
            }
        }
    }

    // One receiver: its collections in turn until one answers, within Corsair.BudgetMs. The level is asked, then asked again
    // to confirm (two different answers are no reading: one of them was another program's); the Virtuoso is asked its charge
    // state after.
    private static BatteryRead? Read(Corsair.Model model, List<HidInfo> collections)
    {
        long deadline = Environment.TickCount64 + Corsair.BudgetMs;
        int Left(int most) => (int)Math.Min(most, Math.Max(0, deadline - Environment.TickCount64));
        foreach (var info in collections)
        {
            if (Left(1) <= 0) break;
            using var device = new HidDevice(info) { StripZero = true };
            device.Flush();
            if (model.Session)
                foreach (var (property, target) in new[] { (Corsair.Firmware, Corsair.RouteReceiver), (Corsair.Heartbeat, Corsair.RouteReceiver), (Corsair.Heartbeat, Corsair.RouteDevice) })
                {
                    if (!Send(device, Corsair.Request(model, property, target))) break;
                    Drain(device, Left(800));
                }
            int? first = null;
            byte route = Corsair.RouteDevice;
            foreach (var each in Corsair.Routes(model))
            {
                route = each;
                if (!Send(device, Corsair.Request(model, Corsair.Level, route))) break;
                if ((first = Ask(device, Left(Corsair.AskMs), reply => Corsair.Percent(reply, each))) is not null) break;
            }
            if (first is null) continue;
            if (Send(device, Corsair.Request(model, Corsair.Level, route)) && Ask(device, Left(Corsair.ConfirmMs), reply => Corsair.Percent(reply, route)) is int second && second != first) return null;
            bool charging = Corsair.AsksCharging(model) ? Send(device, Corsair.Request(model, Corsair.ChargeState, route))
                && Ask(device, Left(Corsair.ConfirmMs), reply => Corsair.Charging(reply, route) is { } state ? state ? 1 : 0 : null) == 1
                : model.Cable;
            return new(first, charging);
        }
        return null;
    }

    // A collection that refuses the request (not the receiver's protocol collection) is passed over.
    private static bool Send(HidDevice device, byte[] request)
    {
        try { device.Write(request); return true; }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or TimeoutException) { return false; }
    }

    // The first report that parses, within the window; other reports (the receiver's notices, other answers) are passed over.
    private static int? Ask(HidDevice device, int windowMs, Func<byte[], int?> parse)
    {
        long deadline = Environment.TickCount64 + windowMs;
        while (Environment.TickCount64 < deadline)
        {
            if (device.Read((int)Math.Max(1, deadline - Environment.TickCount64)) is not { } report) return null;
            if (parse(report) is { } value) return value;
        }
        return null;
    }

    private static void Drain(HidDevice device, int windowMs)
    {
        long deadline = Environment.TickCount64 + windowMs;
        while (Environment.TickCount64 < deadline && device.Read((int)Math.Max(1, deadline - Environment.TickCount64)) is not null) { }
    }
}
