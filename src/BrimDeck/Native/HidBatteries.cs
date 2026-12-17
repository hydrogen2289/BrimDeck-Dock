using System.IO;
using System.Windows.Threading;
using BrimDeck.Core;
using Windows.Devices.Enumeration;

namespace BrimDeck.Native;

// The batteries that only the devices' own protocols tell, over HID: Logitech receivers and cables (HID++), Razer mice and
// keyboards, the 2.4 GHz mice and keyboards of ATK, VXE, VGN, Pulsar, MCHOSE, Endgame Gear, VAXEE, Inphic, AJAZZ, WLmouse,
// G-Wolves, LAMZU, Ninjutso, LINGBAO, NZXT, CHERRY, HECATE, iRocks, DAREU and the Endgame Gear XM2we (those whose vendor and
// product are known; the 3554:FA09 keyboards by the model their receiver names), the Logitech G headsets, ASUS ROG mice,
// keyboards and headsets (the ROG Omni receiver's paired devices too), SteelSeries mice, Rapoo's first generation, SteelSeries,
// HyperX and MCHOSE headsets, Corsair's receivers (CorsairReader), the receivers that send their battery unasked (Attack Shark,
// DELUX, Inphic ZHEN, Rapoo, AULA G9, the Steam Controller puck, JBL Quantum 910, PULSE 3D, Cloud Flight 2: only listened to,
// PushEvents), PlayStation controllers, Apple's Magic Trackpad, Magic Mouse and Magic Keyboard (on Bluetooth and their cable),
// and any device that carries the standard HID battery usages. The protocols themselves
// are in Core (DeviceProtocols.cs); this sends them. Every request only reads: nothing is set on any device (a Logitech
// receiver's wireless notices aside, HidppEvents).
// One worker thread at below normal priority does the I/O, so a slow device never holds the panel, while the page or the
// collapsed reading shows (DeviceDemand.Watch), and not at all otherwise, when it lets every handle go and ends (the next start
// makes a new one). Each kind is read as often as DevicePolling has it: the brands that only answer when asked every 15
// seconds, the PlayStation controllers (only listened to) every 5, and the Logitech devices every 30, their own events
// (HidppEvents) bringing a change in between at once. Two threads of their own take what would hold that pass: the receivers
// that send their battery unasked are listened to all the time (PushEvents), each reading standing until the device sends
// another, and the Corsair receivers, whose answer takes seconds, are read once a minute (CorsairReader); both hand their
// readings back to the worker, which lists them at once. A device or a cable plugged in or pulled out has every device read
// again within a moment, and twice more a few seconds later (a watcher over the HID collections); so do the computer waking
// and the user coming back (ReadNow). While the user is away (DevicePolling.Away) the brands and the Logitech devices are not
// asked on the timer. On Bluetooth, only the collections a reader here speaks to are opened (Spoken).
internal sealed class HidBatteries(Dispatcher dispatcher, Action<DeviceSource, IReadOnlyList<DeviceBattery>> report) : IDeviceSource
{
    private static readonly DeviceSource[] Sources = [DeviceSource.Logitech, DeviceSource.Razer, DeviceSource.SteelSeries, DeviceSource.HyperX, DeviceSource.Sony, DeviceSource.Hid];
    private readonly AutoResetEvent _wake = new(false);
    // Guards _thread between Start and the worker ending itself.
    private readonly object _gate = new();
    private Thread? _thread;
    private volatile DeviceDemand _demand;
    private volatile bool _disposed;
    private DeviceWatcher? _arrivals;
    private int _generation;
    // The worker's own: each collection's attributes by path, Bluetooth paths already known to be non-spoken, and what each Logitech device slot was found to be.
    private readonly Dictionary<string, HidInfo> _infos = [];
    private readonly HashSet<string> _ignoredBluetooth = new(StringComparer.OrdinalIgnoreCase);
    private readonly LogitechReader _logitech = new();
    private readonly Dictionary<string, (DeviceBattery Device, int Missed)> _lastRead = [];
    // Set once a pass over the collections has finished since the start.
    private volatile bool _listed;
    public bool Listed => _listed;

    // Started, the worker reads at once whatever is due (DevicePolling).
    public void Start(DeviceDemand demand)
    {
        var was = _demand;
        lock (_gate)
        {
            _demand = demand;
            _events ??= new HidppEvents(Received);
            _pushes ??= new PushEvents(Side);
            _corsair ??= new CorsairReader(Side);
            if (_thread is null)
            {
                _thread = new Thread(Run) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "BrimDeck HID batteries" };
                _thread.Start();
            }
        }
        if (demand == DeviceDemand.Watch) WatchArrivals(); else StopArrivals();
        if (demand != was) Wake();
    }

    public void Stop()
    {
        _demand = DeviceDemand.None;
        // Started again before the worker has noticed, it lists afresh rather than from where it was.
        _listed = false; _restart = true;
        StopArrivals(); StopListeners();
        Wake();
        foreach (var source in Sources) report(source, []);
    }

    // The page opened: the worker reads what is due. ReadNow: every device at once (the computer woke), or every device but the
    // keyboards and mice not used since they were last asked (the user came back; DeviceUse).
    public void Refresh() { if (_demand == DeviceDemand.Watch) Wake(); }
    public void ReadNow(bool woke)
    {
        if (_demand != DeviceDemand.Watch) return;
        if (woke) _forced = true; else _returned = true;
        _corsair?.ReadNow(atOnce: woke);
        Wake();
    }

    public void Dispose()
    {
        _disposed = true; _demand = DeviceDemand.None;
        StopArrivals();
        _events?.Dispose(); _pushes?.Dispose(); _corsair?.Dispose();
        Wake();
    }
    private void StopListeners() { _events?.Stop(); _pushes?.Stop(); _corsair?.Stop(); }

    // The worker's event lives as long as the process: set from the UI thread and the watcher's threads, it is never disposed
    // under them.
    private void Wake() => _wake.Set();
    private const long Never = DeviceAsk.Never;
    // When each kind of reading was last taken (Environment.TickCount64), the worker's own: the Logitech devices, those only
    // asked (every other brand and the standard usages) and those only listened to (the PlayStation controllers).
    private long _logitechAt = Never, _askAt = Never, _listenAt = Never;
    private volatile bool _arrived, _removed, _forced, _returned;
    // The worker's own: whether it has made a full pass since it started (_listed waits for the UI thread to take the result).
    private bool _scanned;
    private volatile bool _restart;
    // The worker's own: the switches as the last pass saw them (DeviceReadSwitches).
    private IReadOnlySet<string>? _offSeen;
    // The worker's own: each source's current list, as last reported.
    private readonly Dictionary<DeviceSource, List<DeviceBattery>> _current = [];

    // ----- Logitech events (HidppEvents) -----

    private HidppEvents? _events;
    private readonly System.Collections.Concurrent.ConcurrentQueue<(string Group, byte[] Report)> _pending = new();
    // Each Logitech slot's battery feature index, from the worker's reads, for the listener's thread to tell a battery event
    // from the rest.
    private volatile Dictionary<(string Group, byte Index), (byte Feature, int Battery)> _indices = [];

    // On the listener's thread: a battery event or a link notice is queued for the worker, which is woken; every other report
    // (another program's reply, another feature's event) is dropped here.
    private void Received(string group, byte[] report)
    {
        if (Hidpp.Connection(report) is null
            && !(Hidpp.Event(report) is { Event: 0 } e && _indices.TryGetValue((group, e.Device), out var battery) && battery.Feature == e.Feature)) return;
        _pending.Enqueue((group, report));
        Wake();
    }

    // The worker applies what came: a battery event is the device's reading at once; a link lost leaves its last reading,
    // asleep; a link made has the Logitech devices read now. True when a reading changed.
    private bool ApplyEvents(ref bool linkUp)
    {
        bool changed = false;
        while (_pending.TryDequeue(out var item))
        {
            var (group, report) = item;
            DeviceBattery? device = null;
            if (Hidpp.Connection(report) is { } connection)
            {
                if (connection.Linked) { linkUp = true; _linked.Add((group, connection.Device)); continue; }
                device = _logitech.LinkLost(group, connection.Device);
            }
            else if (Hidpp.Event(report) is { } e && _indices.TryGetValue((group, e.Device), out var battery) && battery.Feature == e.Feature)
                device = _logitech.Event(group, e.Device, battery.Battery, e.Parameters);
            if (device is null || device.Hardware is { } hardware && DeviceReadSwitches.IsOff(hardware)) continue;
            if (!_current.TryGetValue(DeviceSource.Logitech, out var list)) _current[DeviceSource.Logitech] = list = [];
            int at = list.FindIndex(known => known.Key == device.Key);
            if (at >= 0 && list[at] == device) continue;
            if (at >= 0) list[at] = device; else list.Add(device);
            _lastRead[device.Key] = (device, 0);
            changed = true;
        }
        return changed;
    }

    // ----- Readings from the worker's two helpers (PushEvents, CorsairReader) -----

    private PushEvents? _pushes;
    private CorsairReader? _corsair;
    private readonly System.Collections.Concurrent.ConcurrentQueue<(string Origin, DeviceBattery Device)> _sideQueue = new();
    // The worker's own: the helpers' current readings, by where each came from (a pushed collection's path, a Corsair device's
    // key). A reading stands until its device sends another or its collection goes (Scan).
    private readonly Dictionary<string, DeviceBattery> _side = new(StringComparer.OrdinalIgnoreCase);

    // On a helper's thread: queued for the worker, which is woken.
    private void Side(string origin, DeviceBattery device)
    {
        _sideQueue.Enqueue((origin, device));
        Wake();
    }

    // The worker takes what came into its current lists. True when a reading changed.
    private bool ApplySide()
    {
        bool changed = false;
        while (_sideQueue.TryDequeue(out var item))
        {
            var (origin, device) = item;
            // A reading that was under way as the user turned the device's reading off is not shown.
            if (_demand == DeviceDemand.None || !Attached(device) || DeviceReadSwitches.IsOff(device.Hardware!)) continue;
            _side[origin] = device;
            if (!_current.TryGetValue(device.Source, out var list)) _current[device.Source] = list = [];
            int at = list.FindIndex(known => known.Key == device.Key);
            if (at >= 0 && list[at] == device) continue;
            if (at >= 0) list[at] = device; else list.Add(device);
            _lastRead[device.Key] = (device, 0);
            changed = true;
        }
        return changed;
    }
    // Whether the collection a helper's reading came through is still there (its vendor and product).
    private bool Attached(DeviceBattery device) => device.Hardware is { } hardware && _hardware.Contains(hardware);
    // The vendors and products of the collections there now ("VVVV:PPPP"), from the last pass (Scan).
    private HashSet<string> _hardware = new(StringComparer.OrdinalIgnoreCase);

    // A pushed reading as the device it is (PushEvents): the Steam puck holds a controller per interface.
    internal static DeviceBattery Pushed(HidInfo info, Pushes.Kind kind, BatteryRead state, string? name)
    {
        string key = Key("push", info) + (kind == Pushes.Kind.SteamPuck ? ":" + info.Interface : "");
        return new DeviceBattery(key, name ?? Pushes.Name(kind, null, info.Product), Pushes.KindOf(kind), Pushes.Source(kind), state.Percent)
            { Charging = state.Charging, Accuracy = state.Accuracy, Asleep = state.Asleep, Hardware = Devices.Hardware(info.Vendor, info.Product) };
    }

    // HID collections that come or go while the page shows wake the worker; the first listing (every collection there is) does not.
    private void WatchArrivals()
    {
        if (_arrivals is not null) return;
        int generation = Interlocked.Increment(ref _generation);
        try
        {
            var watcher = DeviceInformation.CreateWatcher("System.Devices.InterfaceClassGuid:=\"{4D1E55B2-F16F-11CF-88CB-001111000030}\" AND System.Devices.InterfaceEnabled:=System.StructuredQueryType.Boolean#True",
                [], DeviceInformationKind.DeviceInterface);
            bool listed = false;
            // Set and read on the watcher's threads.
            watcher.EnumerationCompleted += (_, _) => Volatile.Write(ref listed, true);
            watcher.Added += (_, _) => { if (Volatile.Read(ref listed) && generation == Volatile.Read(ref _generation)) { _arrived = true; Wake(); } };
            watcher.Removed += (_, update) =>
            {
                // When each USB device last lost a collection, for a first try it may have followed (Present).
                if (Hid.Ids(update.Id) is var (vendor, product) and not (0, 0) && !Hid.IsBluetooth(update.Id))
                    Removals[Devices.Hardware(vendor, product)] = Environment.TickCount64;
                if (Volatile.Read(ref listed) && generation == Volatile.Read(ref _generation)) { _removed = true; Wake(); }
            };
            // A watcher that does not handle updates stops reporting arrivals after its first listing.
            watcher.Updated += (_, _) => { };
            watcher.Start();
            _arrivals = watcher;
        }
        catch { }
    }
    private void StopArrivals()
    {
        Interlocked.Increment(ref _generation);
        try { if (_arrivals?.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted) _arrivals.Stop(); } catch { }
        _arrivals = null;
    }

    private void Run()
    {
        while (!_disposed)
        {
            try { if (!Pass()) return; }
            catch { _wake.WaitOne(DevicePolling.Ask.Interval); }
        }
    }

    // One round of the worker: the events that came, the readings that are due, then the wait for the next. False once nothing
    // is wanted: the thread ends.
    private bool Pass()
    {
        var demand = _demand;
        if (_restart) { _restart = false; _scanned = false; }
        if (demand != DeviceDemand.None)
        {
            // A collection that came or went (a cable put into or pulled out of a device that also has a receiver) reads every device
            // again at once, and twice more a few seconds apart: the device stays through its receiver, its charging changes with the
            // cable, and a collection that has just arrived often cannot be opened yet. A burst of arrivals (a receiver brings
            // several collections) is read once.
            bool changed = _arrived || _removed; _arrived = _removed = false;
            if (changed || !_scanned) Thread.Sleep(300);
            if (changed) _followUps = FollowUps;
            if (changed || _forced) _corsair?.ReadNow(atOnce: true);
            bool followUp = !changed && _followUps > 0 && Due(_askAt, FollowUpDelay);
            if (followUp) _followUps--;
            bool forced = _forced; _forced = false;
            bool returned = _returned; _returned = false;
            bool linkUp = false;
            bool moved = ApplyEvents(ref linkUp) | ApplySide();
            // A read at once (a device came or went, the computer woke, the first pass) reads every device; one for the user
            // coming back, or on the timer, leaves the devices not used since they were last asked (DeviceUse).
            bool atOnce = changed || followUp || forced || !_scanned;
            bool all = atOnce || returned;
            // The user turned a device's reading off or on: the asked devices are gone over at once, so the listeners let go of
            // a device turned off and its entry loses its level now, not at the next interval.
            var off = DeviceReadSwitches.Off;
            bool switched = !ReferenceEquals(off, _offSeen);
            // A device whose reading was just turned on is read at once, whatever its use.
            var turnedOn = switched && _offSeen is not null ? _offSeen.Where(hardware => !off.Contains(hardware)).ToHashSet(StringComparer.OrdinalIgnoreCase) : [];
            _offSeen = off;
            bool logitech = all || linkUp || DevicePolling.Logitech.Due(_logitechAt);
            bool ask = all || switched || DevicePolling.Ask.Due(_askAt);
            // Listened to only while a PlayStation controller is there; a new one is found by the next full pass.
            bool listen = all || _current.TryGetValue(DeviceSource.Sony, out var sony) && sony.Count > 0 && Due(_listenAt, DevicePolling.Listen);
            if (logitech || ask || listen)
            {
                try { Scan(logitech, ask, listen, atOnce, turnedOn); moved = true; }
                catch { }
                if (logitech) _linked.Clear();
                // A pass counts as done even when it failed, so a failing one is tried again at its next interval, not at once.
                long now = Environment.TickCount64;
                if (logitech) _logitechAt = now;
                if (ask) _askAt = now;
                if (listen) _listenAt = now;
                _scanned = true;
                if (logitech) _indices = _logitech.BatteryIndices();
                // A receiver whose reading the user turned off is not listened to either, from the next pass on.
                _events?.Watch([.. _logitech.Groups.Where(group => !DeviceReadSwitches.IsOff(Devices.Hardware(group.Long.Vendor, group.Long.Product)))]);
            }
            // A pass that failed as a whole reports nothing: the last readings stay.
            if (moved && _demand != DeviceDemand.None && !_disposed) Publish();
            DeviceReadStore.Save();
        }
        else
        {
            // _seen and _readAs stay: a device there when the page closed has not arrived anew when it opens again.
            _infos.Clear(); _ignoredBluetooth.Clear(); _logitech.Clear(); _lastRead.Clear(); _slow.Clear(); _current.Clear(); _pending.Clear(); _indices = []; _hardware = new(StringComparer.OrdinalIgnoreCase);
            _side.Clear(); _sideQueue.Clear(); _silentAt.Clear(); _readGroup.Clear(); _deviceOf.Clear(); _linked.Clear();
            _listed = false; _scanned = false; _followUps = 0; _logitechAt = _askAt = _listenAt = Never;
            StopListeners();
            // Nothing is wanted: the thread ends rather than wait, and the next Start makes a new one. Started again meanwhile,
            // it goes round at once.
            lock (_gate)
            {
                if (_demand != DeviceDemand.None) return true;
                _thread = null;
                return false;
            }
        }
        _wake.WaitOne(NextWait());
        return true;
    }
    // The passes still to make after a collection came or went, and the wait before each.
    private const int FollowUps = 2;
    private static readonly TimeSpan FollowUpDelay = TimeSpan.FromSeconds(2);
    private int _followUps;

    // The waits that are no DeviceAsk: the follow-ups after a device came or went (reads made at once, which the rule lets
    // through) and the PlayStation listening (which sends nothing). The asked kinds are timed by their DeviceAsk (DevicePolling).
    private static bool Due(long at, TimeSpan interval) => at == Never || Environment.TickCount64 - at >= (long)interval.TotalMilliseconds - 50;
    private static long Left(long at, TimeSpan interval) => at == Never ? 0 : (long)interval.TotalMilliseconds - (Environment.TickCount64 - at);
    private TimeSpan NextWait()
    {
        if (_followUps > 0) return FollowUpDelay;
        // While the user is away an asked kind is a whole interval off (DeviceAsk.Left); input wakes the worker (ReadNow).
        long wait = Math.Min(DevicePolling.Logitech.Left(_logitechAt), DevicePolling.Ask.Left(_askAt));
        if (_current.TryGetValue(DeviceSource.Sony, out var sony) && sony.Count > 0) wait = Math.Min(wait, Left(_listenAt, DevicePolling.Listen));
        return TimeSpan.FromMilliseconds(Math.Clamp(wait, 500, DevicePolling.Ask.Milliseconds));
    }

    // Every source's current list, to the UI thread.
    private void Publish()
    {
        var lists = Sources.Select(source => (source, (IReadOnlyList<DeviceBattery>)(_current.TryGetValue(source, out var list) ? [.. list] : []))).ToList();
        dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (_demand == DeviceDemand.None || _disposed) return;
            foreach (var (source, list) in lists) report(source, list);
            _listed = true;
        });
    }

    // ----- One pass over the collections -----

    // Collections whose feature reports timed out, left alone until then (Environment.TickCount64).
    private readonly Dictionary<string, long> _slow = [];

    // The sources each kind of reading lists.
    private static readonly DeviceSource[] Asked = [DeviceSource.Razer, DeviceSource.SteelSeries, DeviceSource.HyperX, DeviceSource.Hid];

    // One pass over the collections, reading the kinds that are due (Pass) into the current lists; the others keep theirs.
    // atOnce: every device is read whatever its use; turnedOn: the ids whose reading was just turned on, read whatever their use
    // (DeviceUse).
    private void Scan(bool logitech, bool ask, bool listen, bool atOnce = true, IReadOnlySet<string>? turnedOn = null)
    {
        var found = new Dictionary<DeviceSource, List<DeviceBattery>>();
        // The physical device the readers are asking now (DeviceUse.Of), noted for each reading they give (_deviceOf).
        string? reading = null;
        // A device read on two collections is one entry: a reading it answered beats one that found it asleep.
        void Add(DeviceBattery device)
        {
            if (reading is not null) _deviceOf[device.Key] = reading;
            if (!found.TryGetValue(device.Source, out var list)) found[device.Source] = list = [];
            int same = list.FindIndex(known => known.Key == device.Key);
            if (same < 0) list.Add(device);
            else if (list[same].Asleep && !device.Asleep) list[same] = device;
            else if (device.Source == DeviceSource.Hid && !device.Asleep && !list[same].Asleep && (device.Percent is null || list[same].Percent is null))
            {
                var prior = list[same];
                var measured = prior.Percent is not null ? prior : device;
                list[same] = measured with { Charging = prior.Charging || device.Charging };
            }
        }
        var paths = Hid.Paths();
        // Windows listing no HID collection at all (a machine always has some) is a listing that failed: the last readings stay,
        // and no device counts as gone or come.
        if (paths.Count == 0 && _infos.Count > 0) throw new IOException("No HID collection was listed.");
        var present = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
        if (_infos.Count > 0)
            foreach (var gone in _infos.Keys.Where(path => !present.Contains(path)).ToList()) _infos.Remove(gone);
        if (_ignoredBluetooth.Count > 0) _ignoredBluetooth.IntersectWith(present);
        var infos = new List<HidInfo>(paths.Count);
        foreach (var path in paths)
        {
            if (_ignoredBluetooth.Contains(path)) continue;
            if (!_infos.TryGetValue(path, out var info))
            {
                // A Bluetooth collection no reader here speaks to is not opened at all (its level comes from Windows). One that
                // is has its name and serial read as on USB: the serial keeps two pads of one model apart (a classic Bluetooth
                // path carries no address).
                bool bluetooth = Hid.IsBluetooth(path);
                if (bluetooth && !Spoken(Hid.Ids(path))) { _ignoredBluetooth.Add(path); continue; }
                // A collection that could not be opened (its driver still starting) is tried again next time.
                info = Hid.Query(path, batteries: !bluetooth);
                if (info is not null) _infos[path] = info;
            }
            if (info is not null) { Sort(info); infos.Add(info); }
        }
        _hardware = infos.Select(info => Devices.Hardware(info.Vendor, info.Product)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var resting = ask ? Resting(infos, atOnce, turnedOn) : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool Rest(HidInfo info) => resting.Count > 0 && DeviceOf(info) is { } device && resting.Contains(device);
        Present(infos);
        _passInfos = infos;
        var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Try(Func<IEnumerable<DeviceBattery>> read)
        {
            try { foreach (var device in read()) Add(device); }
            catch { }
        }

        // The brands whose request and reply are two steps another program can come between stand aside while that brand's own
        // software runs (VendorSoftware). The processes are looked up once, and only if such a device is here.
        HashSet<DeviceBrand>? software = null;
        bool Aside(int vendor)
        {
            if (VendorSoftware.BrandOf(vendor) is not { } brand) return false;
            software ??= RunningSoftware();
            return software.Contains(brand);
        }

        // A kind not due this pass still claims its collections, so no other reader takes them.
        // A device whose reading the user turned off (DeviceReadSwitches) is sent nothing and listened to by nothing.
        static bool Off(HidInfo info) => DeviceReadSwitches.IsOff(Devices.Hardware(info.Vendor, info.Product));
        // The HID++ collections: the receivers' and cabled devices' 0xFF00 pair, and the G headsets' one collection
        // (Hidpp.HeadsetCollection).
        var hidpp = infos.Where(info => info.Vendor == Hidpp.Vendor && (info.UsagePage == 0xFF00 || Hidpp.HeadsetCollection(info.Product, info.UsagePage, info.Usage, info.InputLength, info.OutputIds))
            && !Off(info)).ToList();
        if (logitech) Try(() => _logitech.Read(hidpp, claimed, atOnce, _linked, turnedOn));
        else foreach (var info in hidpp) claimed.Add(info.Path);
        if (ask)
            foreach (var group in infos.Where(info => info.Vendor == Razer.Vendor && !Off(info) && !Rest(info)).GroupBy(info => info.Product))
                // Read with Synapse running as well (VendorSoftware says why).
                if (Razer.Find(group.Key) is { } model) { reading = DeviceOf(group.First()); Try(() => ReadRazer(model, [.. group], claimed)); }
                else foreach (var device in group.GroupBy(info => info.Group))
                    if (Razer.Unlisted(group.Key, device.Select(info => info.ProductName).FirstOrDefault(name => name.Length > 0) ?? ""))
                    {
                        reading = DeviceOf(device.First());
                        Try(() => ReadUnlistedRazer([.. device], claimed));
                    }
        // The devices (GroupKey) a dongle protocol has read this pass, and those one sent its request to that gave no reading
        // (ListUnread).
        var answered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unanswered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var reportedZeros = new HashSet<string>();
        // One collection asked by its brand's reader. The device each reading came through is kept with its key (_readGroup).
        // A reader that gave none counts as unanswered only if a request went out: Family sends none to a device whose reads
        // are used up, stopped or not this collection's.
        void AskBrand(HidInfo info, Func<IEnumerable<DeviceBattery>> reader)
        {
            _familyCalls = _familyAsks = 0;
            try
            {
                foreach (var device in reader())
                {
                    var direct = UsbCable(info) is not null;
                    if (direct && device.Percent == 0) reportedZeros.Add(device.Key);
                    Add(direct && device.Asleep ? device with { Asleep = false } : device);
                    _readGroup[device.Key] = info.Group;
                }
            }
            catch { }
            if (claimed.Contains(info.Path)) answered.Add(info.Group);
            else if (_familyCalls == 0 || _familyAsks > 0) unanswered.Add(info.Group);
        }
        // The executables running, looked up once a pass and only if a family that stands aside for its software is here.
        HashSet<string>? familyAside = null;
        static HashSet<string> Running()
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            ProcessSnapshot.Any(file => { names.Add(file.ToString()); return false; });
            return names;
        }
        // The ROG Omni receivers, each read as a whole (its pairing table, then its paired devices).
        foreach (var receiver in infos.Where(info => info.Vendor == Asus.Vendor && info.Product == Asus.OmniReceiver && !info.Bluetooth && !Off(info)).GroupBy(info => info.Group))
            if (ask && !Rest(receiver.First())) { reading = DeviceOf(receiver.First()); Try(() => ReadOmni([.. receiver], claimed)); }
            else foreach (var each in receiver) claimed.Add(each.Path);
        foreach (var info in infos.OrderBy(info => info.Vendor == Dongles.WlmouseVendor && info.UsagePage == 0xFFFF && info.Usage != 0 ? 1 : 0))
        {
            if (claimed.Contains(info.Path) || Off(info)) continue;
            if (info.Vendor == PlayStation.Vendor && (PlayStation.IsDualSense(info.Product) || PlayStation.IsDualShock(info.Product)) && info.UsagePage == 0x01 && info.Usage == 0x05)
            {
                if (listen) Try(() => ReadPlayStation(info, claimed)); else claimed.Add(info.Path);
                continue;
            }
            if (!ask || Rest(info)) continue;
            reading = DeviceOf(info);
            // Apple's Magic devices: their battery input report fetched on the one collection that declares it, once a device.
            if (AppleMagic.Find(info.Vendor, info.Product) is { } apple)
            {
                if (AppleMagic.Collection(info.Vendor, info.Product, info.InputIds, info.InputLength) && !answered.Contains(info.Group))
                    Try(() => ReadApple(apple, info, claimed, answered));
                continue;
            }
            if (Headsets.Find(info.Vendor, info.Product) is { } headset)
            {
                if (Headsets.Reads(headset, info.Interface, info.UsagePage, info.Usage)) Try(() => ReadHeadset(headset, info, claimed, infos));
                continue;
            }
            // AJAZZ shares Inphic's vendor ids: it does not stand aside for Inphic's software. A receiver whose mouse has answered on
            // one collection is not asked again on its others (G-Wolves' receiver has more than one that would take the request).
            if (info.Dongle is { } dongle)
            {
                if (!answered.Contains(info.Group) && (Dongles.IsAjazz(info.Vendor, info.Product) || !Aside(info.Vendor)))
                    AskBrand(info, () => dongle(info, claimed));
            }
            // The brands declared as families (BrandFamilies), on their dongles and cables: the reads each collection takes.
            else if (info.Brand is { Ways.Count: > 0 } brand && !answered.Contains(info.Group)
                && !(brand.Family.StandAsideFor.Count > 0 && (familyAside ??= Running()).Overlaps(brand.Family.StandAsideFor)))
                AskBrand(info, () => ReadBrand(info, claimed, brand.Family, brand.Ways));
        }
        reading = null;
        // Every pass, so a device turned off is never carried over with its last level by a pass of another kind.
        ListOff(found);
        // A device left alone this pass shows as it did: its missed readings and its silence stand as they were (they are not
        // counted again until it is asked), and a silent one still turns asleep once silent for SilentAsleepMs.
        var restingKeys = new HashSet<string>();
        if (resting.Count > 0)
        {
            long restAt = Environment.TickCount64;
            foreach (var source in Asked)
                if (_current.TryGetValue(source, out var shown))
                    foreach (var device in shown.ToList())
                    {
                        if (!_deviceOf.TryGetValue(device.Key, out var of) || !resting.Contains(of) || device.Hardware is { } off && DeviceReadSwitches.IsOff(off)) continue;
                        restingKeys.Add(device.Key);
                        Add(_silentAt.TryGetValue(device.Key, out var since) && restAt - since >= SilentAsleepMs ? device with { Charging = false, Asleep = true } : device);
                    }
        }
        // The receivers that send their battery unasked are listened to all the time (PushEvents), and Corsair's receivers are
        // read on a thread of their own (CorsairReader): this pass only hands them their collections, and lists the readings
        // they have given, while their collections are there.
        var pushes = new List<PushEvents.Collection>();
        var corsair = new List<HidInfo>();
        // A Corsair receiver without the 0xFF42 collection is tried on its other vendor collections (as HaloBattery does).
        var bragi = infos.Where(info => Corsair.Find(info.Vendor, info.Product) is not null && Corsair.Collection(info.UsagePage)).Select(info => info.Group).ToHashSet();
        foreach (var info in infos.Where(info => !claimed.Contains(info.Path) && !info.Bluetooth && !Off(info)))
        {
            if (Pushes.Find(info.Vendor, info.Product, info.UsagePage, info.Usage, info.Interface, info.InputLength) is { } kind) pushes.Add(new(info, kind));
            else if (Corsair.Find(info.Vendor, info.Product) is not null
                && (Corsair.Collection(info.UsagePage) || !bragi.Contains(info.Group) && info.UsagePage >= 0xFF00)) corsair.Add(info);
            else continue;
            claimed.Add(info.Path);
        }
        _pushes?.Watch(pushes);
        _corsair?.Watch(corsair);
        // A helper's reading stands while its device is there and read; one turned off is listed without a level (ListOff).
        foreach (var (origin, device) in _side.ToList())
        {
            if (!Attached(device) || device.Hardware is { } hardware && DeviceReadSwitches.IsOff(hardware)) { _side.Remove(origin); continue; }
            Add(device);
        }
        // The standard battery usages, on whatever no vendor protocol read. Bluetooth collections are left out (their level comes
        // from Windows, and a feature report over the air can wait on a sleeping device), and so is one that timed out lately.
        // So are power devices (a UPS on the Power Device or Battery System page, 0x84 and 0x85), which are not wireless
        // devices and often count their charge in capacity units rather than percent.
        long now = Environment.TickCount64;
        foreach (var info in infos.Where(info => ask && info.HasStandardBattery && !Off(info) && !claimed.Contains(info.Path) && !Rest(info)
            && (!_slow.TryGetValue(info.Path, out var until) || now >= until)))
        {
            reading = DeviceOf(info);
            try
            {
                if (ReadUsage(info) is { } device)
                {
                    if (device.Percent == 0) reportedZeros.Add(device.Key);
                    Add(device);
                }
            }
            catch (TimeoutException) { _slow[info.Path] = now + 10 * 60_000; }
            catch { }
        }
        reading = null;
        // A standard report may supply the level even when the vendor's interface has no battery command.
        HashSet<string> silent = ask ? ListUnread(infos, claimed, unanswered, found) : [];
        // A mouse on its cable is not listed a second time through its receiver, which finds it asleep (Dongles.AjazzShadowed,
        // Dongles.Shadowed).
        void DropShadowed()
        {
            foreach (var source in new[] { DeviceSource.Hid, DeviceSource.SteelSeries })
                if (found.TryGetValue(source, out var list))
                {
                    var shadowed = list.Where(device => Dongles.AjazzShadowed(device, list) || Dongles.Shadowed(device, list)).ToList();
                    list.RemoveAll(shadowed.Contains);
                }
        }

        var read = new HashSet<DeviceSource>();
        if (logitech) read.Add(DeviceSource.Logitech);
        if (ask) read.UnionWith(Asked);
        if (listen) read.Add(DeviceSource.Sony);

        // A receiver that answers for a mouse asleep or switched off says 0 % and not charging (G-Helper, vigil-watt and HaloBattery
        // read it so): that is no reading, so the last one stands, asleep, rather than an empty battery. A reader that found the
        // mouse asleep without a level (the receiver said so) keeps its last reading the same way; one never read is not listed.
        foreach (var source in Asked)
        {
            if (!found.TryGetValue(source, out var list)) continue;
            for (int i = list.Count - 1; i >= 0; i--)
            {
                if (restingKeys.Contains(list[i].Key)) continue;
                if (list[i] is { Percent: 0, Charging: false } placeholder && !reportedZeros.Contains(placeholder.Key))
                    list[i] = _lastRead.TryGetValue(placeholder.Key, out var last) && last.Device.Percent > 0
                        ? last.Device with { Charging = false, Asleep = true } : placeholder with { Percent = null, Asleep = true };
                else if (list[i] is { Percent: null, Asleep: true } asleep)
                {
                    if (_lastRead.TryGetValue(asleep.Key, out var last) && last.Device.Percent > 0) list[i] = last.Device with { Charging = false, Asleep = true };
                    else list.RemoveAt(i);
                }
            }
        }

        // A device that missed one reading (asleep for a moment, busy with its own software) keeps its last one, not charging,
        // until the next pass of its kind; missing twice, it is gone. A device behind a receiver that is still here, asked and
        // silent (ListUnread), is asleep, switched off or out of range, and its receiver has no way to say so: its last level
        // stands for as long as that lasts, as it does behind a receiver that says its device is asleep, and reads asleep once
        // it has been silent for SilentAsleepMs (a device in use misses a reading now and then).
        var seen = new HashSet<string>(found.Values.SelectMany(list => list).Select(device => device.Key));
        foreach (var list in found.Values)
            foreach (var device in list)
            {
                if (restingKeys.Contains(device.Key)) continue;
                _lastRead[device.Key] = (device, 0);
                if (device is { Hardware: { } hardware, Percent: not null }) _readAs[hardware] = device;
            }
        foreach (var key in seen) if (!restingKeys.Contains(key)) _silentAt.Remove(key);
        long passAt = Environment.TickCount64;
        foreach (var (key, (device, missed)) in _lastRead.ToList())
        {
            if (!read.Contains(device.Source) || seen.Contains(key)) continue;
            // The unread listing listed it as "hid:" and a brand's reader now reads it under its own key: the entry it had goes
            // now, not a pass later, so the page never shows one device twice while a device wakes.
            if (device.Hardware is { } listedAs && _readAs.TryGetValue(listedAs, out var readAgain) && seen.Contains(readAgain.Key) && SameDeviceIdentity(key, readAgain.Key))
            {
                _lastRead.Remove(key); _silentAt.Remove(key); _readGroup.Remove(key);
                continue;
            }
            bool kept = device.Percent is not null && silent.Contains(key);
            if (!Present(key) || missed >= 1 && !kept) { _lastRead.Remove(key); _silentAt.Remove(key); _readGroup.Remove(key); continue; }
            if (kept) _silentAt.TryAdd(key, passAt); else _silentAt.Remove(key);
            _lastRead[key] = (device, 1);
            Add(device with { Charging = false, Asleep = device.Asleep || kept && passAt - _silentAt[key] >= SilentAsleepMs });
        }
        if (ask) DropShadowed();
        foreach (var source in read) _current[source] = found.TryGetValue(source, out var list) ? list : [];
        // A device just turned off is listed under its key once (ListOff): a source not read this pass lets its entry go.
        if (DeviceReadSwitches.Off.Count > 0)
            foreach (var (source, list) in _current)
                if (!read.Contains(source)) list.RemoveAll(device => device.Hardware is { } hardware && DeviceReadSwitches.IsOff(hardware) && !(source == DeviceSource.Hid && _offKeys.Contains(device.Key)));
    }

    // The physical device each reading came through (DeviceUse.Of), by its key; the worker's own.
    private readonly Dictionary<string, string> _deviceOf = new(StringComparer.Ordinal);
    private static string? DeviceOf(HidInfo info) => DeviceUse.Of(info.Path);
    // The physical devices to leave alone this pass: read before, and not used since they were last asked (DeviceUse.Due). Every
    // device read through one is asked together, so any use of it counts. A read at once (atOnce, or its reading just turned on)
    // leaves none, and counts as their asking. Only devices whose every reading is of a kind with a use (a mouse, a keyboard, a
    // game controller, a headset), one with a level among them: a device that never answered is asked as before.
    private HashSet<string> Resting(List<HidInfo> infos, bool atOnce, IReadOnlySet<string>? turnedOn)
    {
        var resting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var through = new Dictionary<string, (bool Read, bool Other)>(StringComparer.OrdinalIgnoreCase);
        foreach (var (device, _) in _lastRead.Values)
        {
            if (!Asked.Contains(device.Source) || !_deviceOf.TryGetValue(device.Key, out var of)) continue;
            var (read, other) = through.GetValueOrDefault(of);
            if (DeviceUses.Of(device.Kind) is null) other = true; else if (device.Percent is not null) read = true;
            through[of] = (read, other);
        }
        foreach (var group in infos.GroupBy(DeviceOf))
        {
            if (group.Key is not { } device || !through.TryGetValue(device, out var known) || !known.Read || known.Other) continue;
            var hardware = group.Select(info => Devices.Hardware(info.Vendor, info.Product)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (hardware.Any(DeviceReadSwitches.IsOff)) continue;
            if (atOnce || turnedOn is { Count: > 0 } && hardware.Overlaps(turnedOn)) DeviceUse.Asked(device, InputFrom.Any, "hid");
            else if (!DeviceUse.Due(device, InputFrom.Any, "hid")) resting.Add(device);
        }
        return resting;
    }
    // The Logitech devices whose link came up since the last Logitech pass (HidppEvents), read at once; the worker's own.
    private readonly HashSet<(string Group, byte Index)> _linked = [];
    // A key without its reader prefix: an unread "hid:" key and a brand's key name the same device this way.
    // Compare all of it; two receivers of one model share the last part but are separate devices.
    private static bool SameDeviceIdentity(string a, string b)
    {
        int ai = a.IndexOf(':'), bi = b.IndexOf(':');
        return ai >= 0 && bi >= 0 && a.AsSpan(ai + 1).Equals(b.AsSpan(bi + 1), StringComparison.OrdinalIgnoreCase);
    }

    // The keys listed this pass as turned off (ListOff).
    private readonly HashSet<string> _offKeys = [];
    // The devices the user turned reading off for that are here (one of their collections is): each under the key, name and
    // kind its settings remember, without a level. ListUnread then passes over them.
    private void ListOff(Dictionary<DeviceSource, List<DeviceBattery>> found)
    {
        _offKeys.Clear();
        if (DeviceReadSwitches.Off.Count == 0) return;
        var listed = DeviceReadSwitches.Devices.Where(device => !device.Read).ToList();
        foreach (var device in listed)
        {
            // A key the unread listing gave ("hid:") stands aside for one the device was read under.
            if (!_hardware.Contains(device.Hardware) || device.Key.StartsWith("hid:", StringComparison.Ordinal)
                && listed.Any(other => other.Hardware == device.Hardware && !other.Key.StartsWith("hid:", StringComparison.Ordinal))) continue;
            if (!_offKeys.Add(device.Key)) continue;
            if (!found.TryGetValue(DeviceSource.Hid, out var list)) found[DeviceSource.Hid] = list = [];
            list.Add(new DeviceBattery(device.Key, device.Name, device.Kind, DeviceSource.Hid, null) { Hardware = device.Hardware });
        }
    }
    // The brands whose software is running, from one snapshot of the process names (nothing is opened or allocated per process).
    private static HashSet<DeviceBrand> RunningSoftware()
    {
        var running = new HashSet<DeviceBrand>();
        ProcessSnapshot.Any(file => { VendorSoftware.Note(file, running); return false; });
        return running;
    }

    // A device a brand's reader takes (Dongle) that gave no reading this pass, and has no reading kept from an earlier one: listed
    // without a level, so it can be seen and its reading turned off (asleep, a read not found yet, or turned off already). One
    // entry per device (GroupKey), under its own name. unanswered: the devices (GroupKey) a reader sent its request to this pass
    // that gave no reading. Returns the keys of the levels read through those since the page opened: Scan keeps each of them
    // rather than have its device listed here without one.
    internal HashSet<string> ListUnread(List<HidInfo> infos, HashSet<string> claimed, HashSet<string> unanswered, Dictionary<DeviceSource, List<DeviceBattery>> found)
    {
        var silent = new HashSet<string>();
        var read = found.Values.SelectMany(list => list).Select(device => device.Hardware).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var groups = infos.Where(info => !info.Bluetooth && (info.Dongle is not null || info.Brand is not null || info.HasStandardBattery || UsbCable(info) is not null)).GroupBy(info => info.Group)
            .Where(group => !group.Any(info => claimed.Contains(info.Path))).ToList();
        // First the silent ones with a level read through them: their hardware counts as listed, so no other device of the same
        // vendor and product (a second receiver of the kind) is listed under the key that level stands under.
        foreach (var group in groups.Where(group => unanswered.Contains(group.Key) && UsbCable(group.First()) is null))
        {
            var kept = _lastRead.Where(last => last.Value.Device.Percent is not null && _readGroup.TryGetValue(last.Key, out var through)
                && string.Equals(through, group.Key, StringComparison.OrdinalIgnoreCase)).Select(last => last.Key).ToList();
            if (kept.Count == 0) continue;
            silent.UnionWith(kept);
            var first = group.First();
            read.Add(Devices.Hardware(first.Vendor, first.Product));
        }
        foreach (var group in groups)
        {
            var info = group.FirstOrDefault(each => !string.IsNullOrWhiteSpace(each.ProductName)) ?? group.First();
            var cable = UsbCable(info);
            string hardware = Devices.Hardware(info.Vendor, info.Product);
            // A reading of the device from the last pass is carried through this one (Scan) rather than replaced.
            if (read.Contains(hardware) || cable is null && _lastRead.Values.Any(last => last.Missed == 0 && last.Device.Percent is not null && last.Device.Hardware == hardware)) continue;
            // Under the key, name and kind it was read under, this run or an earlier one (DeviceReadSwitches.Remembered), so it
            // stays the device the user knows, with its place and choices, while it gives no reading.
            DeviceBattery? before = _readAs.TryGetValue(hardware, out var known) ? known : null;
            var remembered = before is null ? DeviceReadSwitches.Remembered(hardware) : null;
            string key = before?.Key ?? remembered?.Key ?? Key("hid", info);
            var kind = before?.Kind ?? remembered?.Kind ?? cable?.Kind ?? (info.Vendor == Dongles.MchoseVendor ? Dongles.MchoseKind(info.Product, info.ProductName)
                : Devices.Named(info.ProductName) ?? group.Select(each => each.Brand?.Family.Kind(Shape(each))).FirstOrDefault(each => each is not null)) ?? DeviceKind.Other;
            string name = before?.Name ?? remembered?.Name ?? cable?.Model ?? NameOf(info, cable is null ? hardware : Devices.KindName(kind) + " (" + hardware + ")");
            if (!found.TryGetValue(DeviceSource.Hid, out var list)) found[DeviceSource.Hid] = list = [];
            list.Add(new DeviceBattery(key, name, kind, DeviceSource.Hid, null) { Hardware = hardware });
            read.Add(hardware);
        }
        // The MK870 in #397 has no collection that a battery reader claims. FL's driver lists its
        // yzw_k210 on the keyboard collection itself. This descriptor is shared with other keyboards,
        // so list the USB product name and send no vendor command. A real reading above takes priority.
        var listedKeyboards = new HashSet<string>();
        foreach (var info in infos.Where(info => !info.Bluetooth && info is
            { Vendor: 0x05AC, Product: 0x024F, UsagePage: 1, Usage: 6, FeatureLength: 65 }))
        {
            string hardware = Devices.Hardware(info.Vendor, info.Product);
            string key = Key("hid", info);
            if (read.Contains(hardware) || claimed.Contains(info.Path) || !listedKeyboards.Add(key)) continue;
            if (!found.TryGetValue(DeviceSource.Hid, out var list)) found[DeviceSource.Hid] = list = [];
            string name = NameOf(info, Devices.KindName(DeviceKind.Keyboard) + " (" + hardware + ")");
            list.Add(new DeviceBattery(key, name, DeviceKind.Keyboard, DeviceSource.Hid, null) { Hardware = hardware });
        }
        return silent;
    }

    // These USB IDs identify the peripheral itself even if the firmware exposes no battery interface.
    // FL's V2 driver assigns 3151:4015 to many keyboards. Use the product string for its model.
    private static (DeviceKind Kind, string? Model)? UsbCable(HidInfo info) => (info.Vendor, info.Product) switch
    {
        (0x3151, 0x4015) => (DeviceKind.Keyboard, null),
        (0x0BDA, KeychronMice.L7MixCable) => (DeviceKind.Mouse, KeychronMice.L7MixName),
        (AulaMice.Sc380Vendor, 0x0136) => (DeviceKind.Mouse, "AULA SC380 Pro"),
        (0x391D, var product) when KeychronMice.VgnCables.TryGetValue(product, out var model) => (DeviceKind.Mouse, model),
        (AtkHeadsets.Vendor, var product) when AtkHeadsets.CableName(product) is { } model => (DeviceKind.Headphones, model),
        (NvidiaShield.Vendor, NvidiaShield.Product2015) => (DeviceKind.Controller, "NVIDIA SHIELD Controller"),
        _ => null,
    };
    // How long a device behind a receiver that is still here may be silent before its kept level reads asleep (Scan): two
    // intervals of asking, so the third pass in a row without an answer, however many passes a device plugged in or pulled
    // out adds in between.
    private static readonly long SilentAsleepMs = 2 * DevicePolling.Ask.Milliseconds - 1000;
    // The worker's own: when each kept level's device was first found silent, and the device (GroupKey) each key was last
    // read through by its brand's reader.
    private readonly Dictionary<string, long> _silentAt = [];
    private readonly Dictionary<string, string> _readGroup = [];
    // The last reading of each hardware a dongle or family reader gave this run, for the key it is listed under unread.
    private readonly Dictionary<string, DeviceBattery> _readAs = new(StringComparer.OrdinalIgnoreCase);

    // Whether a collection still present belongs to the device a key names (its vendor and product are in the key; a Logitech
    // device's key names its unit, so any Logitech collection will do).
    private bool KeyOwner(string key)
    {
        foreach (var hardware in _hardware) if (key.Contains(hardware, StringComparison.Ordinal)) return true;
        return false;
    }
    // A Logitech device's key names its unit, not its receiver: it is present while the receiver it was read through is.
    private bool Present(string key) => key.StartsWith("logitech:", StringComparison.Ordinal)
        ? _logitech.Receiver(key) is { } group && _infos.Values.Any(info => info.Group == group)
        : KeyOwner(key);

    // Whether a reader here speaks to a vendor and product over Bluetooth (from the path, before it is opened): PlayStation
    // controllers, the headsets, Razer's models and Apple's Magic devices. Logitech's Bluetooth collections carry HID++ on a page the receiver reader
    // does not use, and the 2.4 GHz brands are read on their dongles only, so neither is opened over the air.
    internal static bool Spoken((int Vendor, int Product) ids) => ids.Vendor == PlayStation.Vendor
        || ids.Vendor == Razer.Vendor && Razer.Find(ids.Product) is not null || Headsets.Find(ids.Vendor, ids.Product) is not null
        || AppleMagic.Find(ids.Vendor, ids.Product) is not null;

    // A stable key for a device on a collection: its vendor and product, and its serial where it has one, else its Bluetooth
    // address where the path carries one (LE). Not the path, which names the USB port: a receiver moved to another port is the same
    // device, still switched off. The price: two receivers of one model without serials are listed as one device.
    private static string Key(string prefix, HidInfo info)
        => $"{prefix}:{info.Vendor:X4}:{info.Product:X4}" + (info.Serial.Length > 0 ? ":" + info.Serial : AddressOf(info) is { } address ? ":" + address : "");
    // Every collection of one device has the same (HidInfo.Group caches it).
    internal static string GroupKey(string path) => Hid.Group(path);
    private static string NameOf(HidInfo info, string fallback) => string.IsNullOrWhiteSpace(info.ProductName) ? fallback : info.ProductName;
    private static string? AddressOf(HidInfo info) => info.Bluetooth ? Devices.AddressIn(info.Path) : null;

    // ----- Razer (razer-battery-report's flow: the battery, then charging) -----

    private IEnumerable<DeviceBattery> ReadRazer(Razer.Model model, List<HidInfo> collections, HashSet<string> claimed)
    {
        if (Razer.IsViperV4(model.Product)) return ReadViperV4(model, collections, claimed);
        return ReadRazerModel(model, collections, claimed);
    }
    private static IEnumerable<DeviceBattery> ReadRazerModel(Razer.Model model, List<HidInfo> collections, HashSet<string> claimed)
    {
        // On the model's interface: the mouse's (or keyboard's) own collection first, then the vendor one; the first that answers.
        int usage = model.Kind == DeviceKind.Keyboard ? 0x06 : 0x02;
        // A model whose interface is not documented (-1): its own collection and the vendor ones on any interface, nothing else.
        var candidates = collections.Where(info => model.Interface < 0
                ? info.UsagePage == 0x01 && info.Usage == usage || UsagePages.Vendor(info.UsagePage)
                : info.Interface < 0 || info.Interface == model.Interface)
            .OrderBy(info => info.UsagePage == 0x01 && info.Usage == usage ? 0 : info.UsagePage >= 0xFF00 ? 1 : 2).ToList();
        foreach (var info in candidates)
        {
            HidDevice device;
            try { device = new HidDevice(info, readWrite: false); }
            catch { continue; }
            using (device)
            {
                var battery = RazerQuery(device, model, Razer.Battery);
                if (battery is null) continue;
                bool charging = !Razer.NoCharging.Contains(model.Product) && RazerQuery(device, model, Razer.ChargingState) is { } state && state != 0;
                foreach (var each in collections) claimed.Add(each.Path);
                yield return new DeviceBattery(Key("razer", info), model.Name, model.Kind, DeviceSource.Razer, Razer.Percent(battery.Value))
                { Charging = charging, Hardware = Devices.Hardware(info.Vendor, info.Product), Address = AddressOf(info) };
                yield break;
            }
        }
    }
    private static byte? RazerQuery(HidDevice device, Razer.Model model, (byte Class, byte Id, byte Size) command)
    {
        var request = new byte[Razer.ReportLength + 1];
        Razer.Request(model.Transaction, command).CopyTo(request, 1);
        for (int attempt = 0; attempt < 5; attempt++)
        {
            if (attempt > 0) Thread.Sleep(10);
            if (!device.SetFeature(request)) return null;
            Thread.Sleep(Math.Max(1, model.WaitMicroseconds / 1000));
            var reply = device.GetFeature(0, Math.Max(device.FeatureLength, Razer.ReportLength + 1));
            if (reply is null || reply.Length < Razer.ReportLength + 1) return null;
            if (Razer.Reply(reply[1..(Razer.ReportLength + 1)], command) is not { } answer) continue;
            if (answer.Status == Razer.Success) return answer.Value;
            if (answer.Status is not (Razer.Busy or Razer.NoResponse)) return null;
        }
        return null;
    }

    // The Viper V4 Pro (Razer.ViperV4Collection): the request set once on its one collection, the reply got back after the
    // model's wait and then at most twice more; after a level, the charging question the same way.
    private static IEnumerable<DeviceBattery> ReadViperV4(Razer.Model model, List<HidInfo> collections, HashSet<string> claimed)
    {
        foreach (var info in collections.Where(info => Razer.ViperV4Collection(info.Interface, info.UsagePage, info.Usage, info.FeatureLength, info.FeatureIds)))
        {
            HidDevice device;
            try { device = new HidDevice(info, readWrite: false); }
            catch { continue; }
            using (device)
            {
                int? percent = ViperV4Ask(device, model, Razer.Battery, Razer.ViperV4Level);
                if (percent is null) continue;
                bool charging = ViperV4Ask(device, model, Razer.ChargingState, reply => Razer.ViperV4Charging(reply) is { } state ? (int?)(state ? 1 : 0) : null) == 1;
                foreach (var each in collections) claimed.Add(each.Path);
                return [new DeviceBattery(Key("razer", info), model.Name, model.Kind, DeviceSource.Razer, percent)
                    { Charging = charging, Hardware = Devices.Hardware(info.Vendor, info.Product), Address = AddressOf(info) }];
            }
        }
        return [];
    }

    private static int? ViperV4Ask(HidDevice device, Razer.Model model, (byte Class, byte Id, byte Size) command, Func<byte[], int?> parse)
    {
        var request = new byte[Razer.ReportLength + 1];
        Razer.Request(model.Transaction, command).CopyTo(request, 1);
        if (!device.SetFeature(request)) return null;
        for (int get = 0; get < Razer.ViperV4Gets; get++)
        {
            Thread.Sleep(get == 0 ? Math.Max(1, model.WaitMicroseconds / 1000) : Razer.ViperV4GapMs);
            if (device.GetFeature(0, Razer.ReportLength + 1) is { } reply && parse(reply) is { } value) return value;
        }
        return null;
    }

    // A Razer device not in the catalog whose name says it has a battery (Razer.Unlisted): each transaction id in turn
    // (Razer.UnlistedTransactions), on each collection that takes the 90-byte feature report (Razer.UnlistedOrder), through
    // Family, so only the transaction id and collection that answered are asked from then on, and a device that never answers is
    // left alone after Family's tries. A collection that refuses the report is not sent the other transaction ids.
    private static IEnumerable<DeviceBattery> ReadUnlistedRazer(List<HidInfo> collections, HashSet<string> claimed)
    {
        var ways = Razer.UnlistedTransactions.ToDictionary(Razer.UnlistedWay);
        foreach (var info in collections.Where(info => info.FeatureLength >= Razer.ReportLength + 1 && info.FeatureIds.Contains(0))
            .OrderBy(info => Razer.UnlistedOrder(info.UsagePage, info.Interface)))
        {
            bool refused = false;
            // A receiver may answer 0x04 (no device behind it) to a transaction id its device does not take: only the kept read's
            // 0x04 is the device asleep, so a first try never keeps the wrong id.
            string? kept = DeviceReadStore.Book.Entry(Devices.Hardware(info.Vendor, info.Product))?.Way;
            (BatteryRead Read, string? Model)? Ask(string way)
            {
                if (refused) return null;
                using var device = new HidDevice(info, readWrite: false);
                return UnlistedQuery(device, ways[way], out refused) is { } read && (!read.Asleep || way == kept) ? (read, null) : null;
            }
            if (Family(info, [.. ways.Keys], Ask) is not { } found) continue;
            foreach (var each in collections) claimed.Add(each.Path);
            return [new DeviceBattery(Key("razer", info), NameOf(info, "Razer"), Devices.Named(info.ProductName) ?? DeviceKind.Other, DeviceSource.Razer, found.Read.Percent)
                { Charging = found.Read.Charging, Asleep = found.Read.Asleep, Hardware = Devices.Hardware(info.Vendor, info.Product), Address = AddressOf(info) }];
        }
        return [];
    }

    // One transaction id's battery request, then after a level its charging question: status 0x04 (the device behind the
    // receiver not answering) is the device asleep; a refused report sets refused.
    private static BatteryRead? UnlistedQuery(HidDevice device, byte transaction, out bool refused)
    {
        refused = false;
        var status = UnlistedAsk(device, transaction, Razer.Battery, out byte raw);
        if (status is null) { refused = true; return null; }
        if (status == Razer.NoResponse) return new BatteryRead(null, Asleep: true);
        if (status != Razer.Success) return null;
        bool charging = UnlistedAsk(device, transaction, Razer.ChargingState, out byte state) == Razer.Success && state != 0;
        return new BatteryRead(Razer.Percent(raw), charging);
    }
    // One question as myfinder-device-battery's razer.py asks it (AGPL; facts only): set, got back 60 ms later and again every
    // 80 ms while the device is busy (0x01) or the reply is a success for another command (another program asking the same
    // collection), for up to a second; set once more after four replies to another command. The reply's status, Success with
    // the value; Busy when no answer came in the time; null when the report was refused.
    private static byte? UnlistedAsk(HidDevice device, byte transaction, (byte Class, byte Id, byte Size) command, out byte value)
    {
        value = 0;
        var request = new byte[Razer.ReportLength + 1];
        Razer.Request(transaction, command).CopyTo(request, 1);
        if (!device.SetFeature(request)) return null;
        int sends = 1, other = 0;
        long deadline = Environment.TickCount64 + 1000;
        Thread.Sleep(60);
        while (true)
        {
            var reply = device.GetFeature(0, Math.Max(device.FeatureLength, Razer.ReportLength + 1));
            if (reply is null || reply.Length < Razer.ReportLength + 1) return null;
            var data = reply[1..(Razer.ReportLength + 1)];
            if (Razer.Reply(data, command) is { Status: Razer.Success } answer) { value = answer.Value; return Razer.Success; }
            bool another = data[0] == Razer.Success;
            if (data[0] != Razer.Busy && !another) return data[0];
            if (Environment.TickCount64 >= deadline) return Razer.Busy;
            if (another && ++other % 4 == 0 && sends < 3)
            {
                if (!device.SetFeature(request)) return null;
                sends++;
            }
            Thread.Sleep(80);
        }
    }

    // ----- Headsets on their own dongles -----

    // Headsets.AsksOne: the collection of each device (its group) that answered last, which alone is asked while it is there.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> HeadsetAnswered = new(StringComparer.OrdinalIgnoreCase);

    private static IEnumerable<DeviceBattery> ReadHeadset(Headsets.Kind kind, HidInfo info, HashSet<string> claimed, List<HidInfo> infos)
    {
        bool one = Headsets.AsksOne(kind);
        if (one && HeadsetAnswered.TryGetValue(info.Group, out var answeredPath) && answeredPath != info.Path
            && infos.Any(other => string.Equals(other.Path, answeredPath, StringComparison.OrdinalIgnoreCase))) return [];
        using var device = new HidDevice(info) { StripZero = true };
        // Where the reply can come on another collection of the interface, those are read as well (Headsets.ReadsSiblings).
        var listeners = new List<HidDevice> { device };
        if (Headsets.ReadsSiblings(kind))
            foreach (var other in infos.Where(other => other.Path != info.Path && other.Interface == info.Interface && other.Group == info.Group && other.InputLength > 0))
                try { listeners.Add(new HidDevice(other) { StripZero = true }); } catch { }
        try
        {
            void Send(byte[] request)
            {
                try { device.Write(request); }
                catch (System.ComponentModel.Win32Exception error) when (error.NativeErrorCode == 1 && Headsets.FeatureFallback(kind)) { device.SetFeature(request); }
            }
            int wait = Headsets.Wait(kind);
            // A dongle whose headset is off is not read: its answer to the level could be a stale one.
            if (Headsets.ConnectionRequest(kind) is { } ask
                && Hid.Transact<object>(listeners, () => Send(ask), r => Headsets.Connected(kind, r) is { } connected ? connected : null, wait) is false) return [];
            var reading = Hid.Transact<object>(listeners, () => Send(Headsets.Request(kind)), r => Headsets.Battery(kind, r) is { } read ? read : null, wait);
            if (reading is not BatteryRead battery) return [];
            if (one)
            {
                HeadsetAnswered[info.Group] = info.Path;
                foreach (var other in infos.Where(other => other.Path != info.Path && other.Group == info.Group && Headsets.Reads(kind, other.Interface, other.UsagePage, other.Usage)))
                    claimed.Add(other.Path);
            }
            bool charging = battery.Charging;
            if (Headsets.ChargingRequest(kind) is { } second)
                charging |= Hid.Transact<object>(listeners, () => Send(second), r => Headsets.Charging(kind, r) is { } state ? state : null, wait) is true;
            claimed.Add(info.Path);
            return [new DeviceBattery(Key("headset", info), NameOf(info, Headsets.Name(kind)), DeviceKind.Headphones, Headsets.Source(kind), battery.Percent)
                { Charging = charging, Accuracy = battery.Accuracy, Asleep = battery.Asleep, Hardware = Devices.Hardware(info.Vendor, info.Product), Address = AddressOf(info) }];
        }
        finally { foreach (var other in listeners.Skip(1)) other.Dispose(); }
    }

    // ----- PlayStation controllers: a few input reports, read as they come -----

    private static IEnumerable<DeviceBattery> ReadPlayStation(HidInfo info, HashSet<string> claimed)
    {
        using var device = new HidDevice(info);
        claimed.Add(info.Path);
        long deadline = Environment.TickCount64 + 300;
        while (Environment.TickCount64 < deadline)
        {
            if (device.Read((int)Math.Max(1, deadline - Environment.TickCount64)) is not { } report) break;
            if (PlayStation.Battery(info.Product, report, info.Bluetooth) is not { } battery) continue;
            string name = PlayStation.IsDualSense(info.Product) ? "DualSense Wireless Controller" : "DUALSHOCK 4 Wireless Controller";
            return [new DeviceBattery(Key("ps", info), NameOf(info, name), DeviceKind.Controller, DeviceSource.Sony, battery.Percent)
                { Charging = battery.Charging, Hardware = Devices.Hardware(info.Vendor, info.Product), Address = AddressOf(info) }];
        }
        // A controller on Bluetooth in its short reports: connected, but without a reading until a game asks for full reports.
        return [new DeviceBattery(Key("ps", info), NameOf(info, "PlayStation Controller"), DeviceKind.Controller, DeviceSource.Sony, null)
            { Hardware = Devices.Hardware(info.Vendor, info.Product), Address = AddressOf(info) }];
    }

    // ----- Apple's Magic Trackpad, Magic Mouse and Magic Keyboard (AppleMagic) -----

    // Input report 0x90 fetched (HidD_GetInputReport's request, a GET_REPORT: it only reads), on the collection opened without
    // access, as Windows keeps a mouse's or keyboard's to itself. A request that times out (a device asleep on Bluetooth)
    // leaves the collection alone for AppleQuietMs; a device that gave no reading is left to the Bluetooth listing, which shows
    // it without a level. Over Bluetooth the entry carries the device's address, so it is the one Bluetooth lists.
    private IEnumerable<DeviceBattery> ReadApple(AppleMagic.Model model, HidInfo info, HashSet<string> claimed, HashSet<string> answered)
    {
        claimed.Add(info.Path);
        long now = Environment.TickCount64;
        if (_slow.TryGetValue(info.Path, out var until) && now < until) return [];
        byte[]? report;
        using (var device = new HidDevice(info, readWrite: false))
        {
            try { report = device.GetInput(AppleMagic.BatteryReport, Math.Max(info.InputLength, 3), timeoutMs: 800); }
            catch (TimeoutException) { _slow[info.Path] = now + AppleQuietMs; return []; }
        }
        if (report is null || AppleMagic.Battery(report) is not { } battery) return [];
        answered.Add(info.Group);
        string? address = AddressOf(info);
        if (address is null && info.Bluetooth)
        {
            if (!_parentAddresses.TryGetValue(info.Path, out address)) _parentAddresses[info.Path] = address = Hid.ParentAddress(info.Path);
        }
        return [new DeviceBattery(Key("apple", info), NameOf(info, model.Name), model.Kind, DeviceSource.Hid, battery.Percent)
            { Charging = battery.Charging, Hardware = Devices.Hardware(info.Vendor, info.Product), Address = address }];
    }
    private const long AppleQuietMs = 2 * 60_000;
    // The worker's own: each classic Bluetooth collection's address, from the device tree (Hid.ParentAddress).
    private readonly Dictionary<string, string?> _parentAddresses = new(StringComparer.OrdinalIgnoreCase);

    // ----- The 2.4 GHz brands -----

    // On their dongles only: a request is never sent to a Bluetooth collection that happens to share a vendor and page. Which
    // collections get which protocol is Dongles.Find's decision (vendor and product pairs that are known, not vendor ids alone).
    private static Func<HidInfo, HashSet<string>, IEnumerable<DeviceBattery>>? Dongle(HidInfo info) => info.Bluetooth ? null
        : Dongles.Find(info.Vendor, info.Product, info.UsagePage, info.ProductName, info.FeatureLength, info.Interface, info.Usage,
            info.InputLength, info.OutputLength, info.Collection, info.OutputIds) switch
        {
            Dongles.Protocol.BitMouse => BitMouse,
            Dongles.Protocol.Compx => Compx,
            Dongles.Protocol.Vgn => Vgn,
            Dongles.Protocol.Endgame => Endgame,
            Dongles.Protocol.Vaxee => Vaxee,
            Dongles.Protocol.Inphic => Inphic,
            Dongles.Protocol.Mchose => Mchose,
            Dongles.Protocol.Ajazz => Ajazz,
            Dongles.Protocol.CompxFramed => CompxFramed,
            Dongles.Protocol.F83 => F83,
            Dongles.Protocol.Nordic => Nordic,
            Dongles.Protocol.MchoseRealtek => MchoseRealtek,
            Dongles.Protocol.Gmouse => Gmouse,
            Dongles.Protocol.Lingbao => Lingbao,
            Dongles.Protocol.Nzxt => Nzxt,
            Dongles.Protocol.Cherry => (info, claimed) => StatusBlock(info, claimed, Dongles.StatusBlock.Cherry),
            Dongles.Protocol.Hecate => (info, claimed) => StatusBlock(info, claimed, Dongles.StatusBlock.Hecate),
            Dongles.Protocol.Asus => ReadAsus,
            Dongles.Protocol.SteelSeries => SteelSeriesMouse,
            Dongles.Protocol.RapooGen1 => RapooGen1,
            Dongles.Protocol.RapooQuery => RapooQuery,
            Dongles.Protocol.Aula => Aula,
            Dongles.Protocol.MchoseKeyboard => MchoseKeyboard,
            Dongles.Protocol.AtkSerial => AtkSerial,
            Dongles.Protocol.EposSerial => EposSerial,
            Dongles.Protocol.CompxSplit => CompxSplit,
            _ => null
        };

    private static DeviceBattery Mouse(string prefix, HidInfo info, string fallback, BatteryRead battery, DeviceKind kind = DeviceKind.Mouse, string? preferredName = null)
        => new(Key(prefix, info), preferredName is { Length: > 0 } ? preferredName : NameOf(info, fallback),
            Devices.Named(info.ProductName) is { } named and not DeviceKind.Other ? named : kind, DeviceSource.Hid, battery.Percent)
        { Charging = battery.Charging, Accuracy = battery.Accuracy, Asleep = battery.Asleep, Hardware = Devices.Hardware(info.Vendor, info.Product), Parts = battery.Parts ?? [] };

    private static IEnumerable<DeviceBattery> BitMouse(HidInfo info, HashSet<string> claimed)
    {
        if (info.Vendor == Dongles.AtkVendor && info.Product == Dongles.AtkNano) return AtkNano(info, claimed);
        using var device = new HidDevice(info);
        // The mouse behind a receiver first; a mouse on its cable answers for itself.
        foreach (byte target in new byte[] { 1, 0 })
        {
            var read = Hid.Transact<object>([device], () => device.Write(Dongles.BitMouseRequest(0x07, target)), r => Dongles.BitMouseBattery(r) is { } b ? b : null, 500);
            if (read is not BatteryRead battery) continue;
            bool charging = Hid.Transact<object>([device], () => device.Write(Dongles.BitMouseRequest(0x0F, target)), r => Dongles.BitMouseCharging(r) is { } c ? c : null, 500) is true;
            claimed.Add(info.Path);
            return [Mouse("atk", info, "ATK / VXE", battery with { Charging = charging })];
        }
        return [];
    }
    // The NANO receiver (Dongles.AtkNanoBattery): only where the collection declares one input report, the mouse behind it
    // asked once, then its charging.
    private static IEnumerable<DeviceBattery> AtkNano(HidInfo info, HashSet<string> claimed)
    {
        if (Dongles.AtkNanoInput(info.InputLength, info.InputIds) is not { } input) return [];
        using var device = new HidDevice(info);
        if (Hid.Transact<object>([device], () => device.Write(Dongles.BitMouseRequest(0x07, 1)), r => Dongles.AtkNanoBattery(r, input) is { } b ? b : null, 1000)
            is not BatteryRead battery) return [];
        bool charging = Hid.Transact<object>([device], () => device.Write(Dongles.BitMouseRequest(0x0F, 1)), r => Dongles.AtkNanoCharging(r, input) is { } c ? c : null, 1000) is true;
        claimed.Add(info.Path);
        return [Mouse("atk", info, "ATK / VXE", battery with { Charging = charging })];
    }

    // The receivers Dongles.Find sends the Compx frame to (the ATK A9 Ultra). atkctl sends it as feature report 8, set then get,
    // which is tried first; only if that gives no reading is it written as an output report, with the overlapped write that has a
    // timeout (Write). Never HidD_SetOutputReport: it is synchronous and has no timeout, and Microsoft documents that some devices
    // do not support it and stop responding after it.
    private static IEnumerable<DeviceBattery> Compx(HidInfo info, HashSet<string> claimed)
    {
        using var device = new HidDevice(info);
        var request = Dongles.CompxRequest(0x04);
        object? read = null;
        if (device.SetFeature(request) && device.GetFeature(0x08, Math.Max(17, device.FeatureLength)) is { } feature) read = Dongles.CompxBattery(feature);
        if (read is null)
        {
            try { read = Hid.Transact<object>([device], () => device.Write(request), r => Dongles.CompxBattery(r) is { } b ? b : null, 500); }
            // A collection with no output report: no reading, and nothing more to try.
            catch (System.ComponentModel.Win32Exception) { }
        }
        if (read is not BatteryRead battery) return [];
        claimed.Add(info.Path);
        return [Mouse("compx", info, "VXE", battery)];
    }

    // VGN's keyboards, and ATK's, which answer the same frame (Dongles.AtkKeyboards). The Z87 Pro's dongle calls itself
    // "ATK Z87 Dongle", so the keyboard's own model name is given where the table has it rather than the dongle's.
    private static IEnumerable<DeviceBattery> Vgn(HidInfo info, HashSet<string> claimed)
    {
        using var device = new HidDevice(info);
        bool atk = info.Vendor == Dongles.AtkVendor;
        Func<byte[], BatteryRead?> parse = !atk ? Dongles.VgnBattery : info.Product == 0x1012 ? Dongles.EvisionKeyboardBattery : Dongles.AtkKeyboardBattery;
        var read = Hid.Transact<object>([device], () => device.Write(Dongles.VgnRequest()), r => parse(r) is { } b ? b : null, atk ? 500 : Dongles.VgnWaitMs);
        if (read is not BatteryRead battery) return [];
        claimed.Add(info.Path);
        return [Mouse(atk ? "atkkb" : "vgn", info, atk ? "ATK" : "VGN", battery, DeviceKind.Keyboard, atk ? Dongles.AtkKeyboard(info.Product) : null)];
    }

    // The AULA F87 PRO's 2.4 GHz receiver (Dongles.AulaRequest): command 0x05 on its 0xFF02 collection. The receiver answers a
    // request with echoes of it; the 0x0A report that carries the charge follows, sometimes only with the request after it,
    // and one request a pass missed it about two times in five (#306, 40 requests 15 s apart on an F87 PRO). So the queue is
    // emptied once and the request sent up to AulaAsks times, each waited on for AulaWaitMs, with nothing dropped between
    // them: a charge that comes late for one request is taken while waiting on the next. While its keyboard sleeps the
    // receiver sends nothing at all (#306): one that has sent nothing for SilentAsleepMs is asked once a pass from then on,
    // until it sends something again, so a sleeping keyboard goes back to one request and one wait a pass. The keyboard is
    // the only device behind the receiver, so no target goes in the frame. The answer to 0x05 names the keyboard
    // (Dongles.AulaModel; several brands share the receiver): the name is kept for the receiver, and the receiver's own
    // product string stands where no known keyboard answered.
    private const int AulaAsks = 3, AulaWaitMs = 500;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> AulaNames = new(StringComparer.OrdinalIgnoreCase);
    // When each receiver was first asked and sent nothing (Environment.TickCount64), until it sends something.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> AulaQuiet = new(StringComparer.OrdinalIgnoreCase);
    private static IEnumerable<DeviceBattery> Aula(HidInfo info, HashSet<string> claimed)
    {
        using var device = new HidDevice(info);
        BatteryRead? battery = null;
        bool heard = false;
        int asks = AulaQuiet.TryGetValue(info.Path, out long since) && Environment.TickCount64 - since >= SilentAsleepMs ? 1 : AulaAsks;
        device.Flush();
        for (int ask = 0; ask < asks && battery is null; ask++)
        {
            device.Write(Dongles.AulaRequest(0x05));
            long deadline = Environment.TickCount64 + AulaWaitMs;
            while (battery is null)
            {
                long left = deadline - Environment.TickCount64;
                if (left <= 0 || Hid.ReadAny([device], (int)left, out var report) is null || report is null) break;
                heard = true;
                if (Dongles.AulaModel(report) is { } model) AulaNames[info.Path] = model;
                battery = Dongles.AulaBattery(report, AulaNames.TryGetValue(info.Path, out var named) ? named : null);
            }
        }
        if (heard) AulaQuiet.TryRemove(info.Path, out _); else AulaQuiet.TryAdd(info.Path, Environment.TickCount64);
        if (battery is not { } level) return [];
        claimed.Add(info.Path);
        return [Mouse("aula", info, "Compx 2.4G keyboard", level, DeviceKind.Keyboard, AulaNames.TryGetValue(info.Path, out var name) ? name : null)];
    }

    // The feature-report brands: set the request, wait, get the reply.
    private static IEnumerable<DeviceBattery> Feature(HidInfo info, HashSet<string> claimed, string prefix, string fallback, byte[] request, int waitMs, Func<byte[], BatteryRead?> parse)
    {
        using var device = new HidDevice(info);
        if (!device.SetFeature(request)) return [];
        Thread.Sleep(waitMs);
        if (device.GetFeature(request[0], device.FeatureLength) is not { } reply || parse(reply) is not { } battery) return [];
        claimed.Add(info.Path);
        return [Mouse(prefix, info, fallback, battery)];
    }
    private static IEnumerable<DeviceBattery> Endgame(HidInfo info, HashSet<string> claimed) => Feature(info, claimed, "endgame", "Endgame Gear", Dongles.EndgameRequest(info.FeatureLength), 350, Dongles.EndgameBattery);
    // The Pulsar X2 Wireless (3710) takes VAXEE's read and is named Pulsar where its product string is empty.
    private static IEnumerable<DeviceBattery> Vaxee(HidInfo info, HashSet<string> claimed) => info.Vendor == 0x3710
        ? Feature(info, claimed, "pulsar", "Pulsar", Dongles.VaxeeRequest(info.FeatureLength), 120, Dongles.VaxeeBattery)
        : Feature(info, claimed, "vaxee", "VAXEE", Dongles.VaxeeRequest(info.FeatureLength), 120, Dongles.VaxeeBattery);

    // Inphic IN9 and Machenike's mice on the same ids: the battery query alone (Dongles.InphicRequest), as Machenike's app sends it.
    // A new sequence number for each request, as the official apps count it up (Dongles.InphicExchange).
    private static int _inphicSequence;
    private static IEnumerable<DeviceBattery> Inphic(HidInfo info, HashSet<string> claimed)
    {
        using var device = new HidDevice(info);
        if (Dongles.InphicExchange(sequence => device.SetFeature(Dongles.InphicRequest(0x20, sequence)), () => device.GetFeature(0x0C, 33), Thread.Sleep,
            () => (byte)(Interlocked.Increment(ref _inphicSequence) % 255 + 1)) is not { } found) return [];
        claimed.Add(info.Path);
        return [Mouse("inphic", info, "Inphic", found.Read, preferredName: Dongles.InphicModel(found.Reply))];
    }

    // ----- Brands read by whichever of their reads a device answers (DeviceReadBook) -----

    // The collections of the current pass, for a reader that needs a sibling of the collection it is given (CompxSplit).
    private static volatile List<HidInfo> _passInfos = [];
    // Every present device's collections ("VVVV:PPPP|page:usage:interface:collection"), set at each pass, for DeviceReadBook.Plan.
    private static volatile HashSet<string> _present = new(StringComparer.OrdinalIgnoreCase);
    // The devices ("VVVV:PPPP") there at the last pass. Kept while the page is closed: a device there then is not new when it
    // opens again, so its reads are not tried afresh each time it opens.
    private readonly HashSet<string> _seen = new(StringComparer.OrdinalIgnoreCase);
    // When each USB device last lost a collection (the watcher's Removed), and when each came during this run (Present).
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> Removals = new(StringComparer.OrdinalIgnoreCase),
        ArrivedAt = new(StringComparer.OrdinalIgnoreCase);
    // The first tries of reads: on which device, which read, and when it was sent and when it ended. A device that loses a
    // collection while one is under way or within ProbeHarmMs of its end was harmed by it (a firmware that resets on it); a
    // device that has just come is not tried for SettleMs (Windows may still be setting it up, dropping a collection on the way).
    private sealed record Tried(string Device, string Way, long Start, long End);
    private static readonly List<Tried> Probed = [];
    private const long ProbeHarmMs = 3000, ProbeKeepMs = 15_000, SettleMs = 5000;
    internal static string Collection(HidInfo info) => $"{info.UsagePage:X4}:{info.Usage:X4}:{info.Interface}:{info.Collection}";

    // On the calling thread: how often Family was entered and how often it went on to ask a read, for Scan to tell a device that
    // gave no reading from one that was sent nothing.
    [ThreadStatic] private static int _familyCalls, _familyAsks;

    // Asks a collection the reads DeviceReadBook plans out of ways (the brand's reads this collection takes, in order): the
    // kept one alone, or each in turn while it is being found. ask: one read on the collection, null when it was not answered;
    // a read that throws (a report the collection refuses, a reply its parser cannot take) counts as not answered. A first try
    // runs under the mark on disk (DeviceReadStore.Probe). The device gone half way (it cannot be opened or written any more),
    // no other read is tried on it. Null when no read answered; the device stays unread, never stopped, for that.
    // Each call counts in _familyCalls, each read it goes on to ask in _familyAsks.
    private static (BatteryRead Read, string? Model, string Way)? Family(HidInfo info, IReadOnlyList<string> ways, Func<string, (BatteryRead Read, string? Model)?> ask,
        IReadOnlySet<string>? probeOnAsleep = null)
    {
        _familyCalls++;
        string device = Devices.Hardware(info.Vendor, info.Product), collection = Collection(info);
        if (ways.Count == 0 || DeviceReadSwitches.IsOff(device)) return null;
        var book = DeviceReadStore.Book;
        bool keptPresent = book.KeptCollection(device) is { } kept && _present.Contains(device + "|" + kept);
        long now = Environment.TickCount64;
        var plan = book.Plan(device, collection, ways, now, keptPresent);
        if (plan.Ways.Count == 0) return null;
        if (plan.Kind == DeviceReadBook.Kind.Probe && ArrivedAt.TryGetValue(device, out var came) && now - came < SettleMs) return null;
        // In a check of a kept read gone quiet, another read that finds the device asleep tells why it is quiet, not that it
        // reads the device better: the kept read stays, and the device shows asleep.
        (BatteryRead Read, string? Model, string Way)? asleep = null, tentative = null;
        foreach (var way in plan.Ways)
        {
            bool first = way != plan.Kept;
            long start = Environment.TickCount64;
            (BatteryRead Read, string? Model)? answer;
            bool gone = false;
            _familyAsks++;
            try { answer = first ? DeviceReadStore.Probe(device, way, () => ask(way)) : ask(way); }
            catch (Exception error) when (error is not OutOfMemoryException) { answer = null; gone = Gone(error); }
            // A read that found the device already gone did not reach it: the one before it (if any) is what a loss follows.
            if (gone) return asleep;
            if (first) lock (Probed) Probed.Add(new(device, way, start, Environment.TickCount64));
            if (answer is not { } found) continue;
            if (plan.Kind == DeviceReadBook.Kind.Recheck && way != plan.Kept && found.Read is { Percent: null, Asleep: true }) { asleep ??= (found.Read, found.Model, way); continue; }
            // A first try that finds the device asleep, of a read that does not settle it (BrandWay.ProbeOnAsleep): the next is tried.
            if (first && probeOnAsleep?.Contains(way) == true && found.Read is { Percent: null, Asleep: true }) { tentative ??= (found.Read, found.Model, way); continue; }
            book.Answered(device, collection, way, DateTimeOffset.Now);
            return (found.Read, found.Model, way);
        }
        if (tentative is { } settled)
        {
            book.Answered(device, collection, settled.Way, DateTimeOffset.Now);
            return settled;
        }
        book.Silent(device, collection, plan.Kind, Environment.TickCount64);
        return asleep;
    }
    // The collection is no longer there: not found, or the device not connected any more.
    private static bool Gone(Exception error) => error is System.ComponentModel.Win32Exception { NativeErrorCode: 2 or 3 or 1167 or 1617 };

    // At each pass: the devices now present, the ones that came anew (their reads may be tried again), and the ones that lost
    // a collection during a first try or just after it (that read harmed them). The watcher's time of the loss decides which
    // read it followed; without it (no watcher), a device gone from the listing counts as lost now.
    private void Present(List<HidInfo> infos)
    {
        var devices = _hardware;
        var book = DeviceReadStore.Book;
        long now = Environment.TickCount64;
        bool first = _seen.Count == 0;
        foreach (var device in devices)
            if (!_seen.Contains(device))
            {
                book.Arrived(device);
                // The devices there at the first pass have not just been plugged in.
                if (!first) ArrivedAt[device] = now;
            }
        lock (Probed)
        {
            var harmed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var tries in Probed.GroupBy(tried => tried.Device, StringComparer.OrdinalIgnoreCase))
            {
                long lost;
                if (Removals.TryGetValue(tries.Key, out var removed)) lost = removed;
                else if (_seen.Contains(tries.Key) && !devices.Contains(tries.Key)) lost = now;
                else continue;
                var culprit = tries.Where(tried => tried.Start <= lost && lost <= tried.End + ProbeHarmMs).MaxBy(tried => tried.Start);
                if (culprit is null) continue;
                book.Harmed(culprit.Device, culprit.Way);
                harmed.Add(culprit.Device);
            }
            Probed.RemoveAll(tried => harmed.Contains(tried.Device) || now - tried.End > ProbeKeepMs);
        }
        foreach (var (device, at) in Removals) if (now - at > ProbeKeepMs) Removals.TryRemove(device, out _);
        foreach (var (device, at) in ArrivedAt) if (now - at > SettleMs) ArrivedAt.TryRemove(device, out _);
        _seen.Clear(); _seen.UnionWith(devices);
        _present = infos.Select(info => Devices.Hardware(info.Vendor, info.Product) + "|" + Collection(info)).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    // Which reader takes a collection: worked out once, when it is first listed (its attributes do not change).
    private static void Sort(HidInfo info)
    {
        if (info.Sorted) return;
        info.Dongle = Dongle(info);
        info.Brand = info.Dongle is null && !info.Bluetooth ? BrandFamilies.Find(Shape(info)) : null;
        info.Sorted = true;
    }

    // ----- Brand families (BrandFamilies): the reads each brand declares, run as it says -----

    internal static HidShape Shape(HidInfo info) => new(info.Vendor, info.Product, info.UsagePage, info.Usage, info.Interface, info.InputLength,
        info.OutputLength, info.FeatureLength, info.OutputIds, info.FeatureIds, info.ProductName) { InputIds = info.InputIds };

    private static IEnumerable<DeviceBattery> ReadBrand(HidInfo info, HashSet<string> claimed, BrandFamily family, IReadOnlyList<BrandWay> ways)
    {
        var shape = Shape(info);
        var byName = ways.ToDictionary(way => way.Name);
        var onAsleep = ways.Where(way => way.ProbeOnAsleep).Select(way => way.Name).ToHashSet();
        if (Family(info, [.. byName.Keys], name => Run(info, byName[name]) is { } read ? (read, null) : null, onAsleep) is not { } found) return [];
        claimed.Add(info.Path);
        return [Mouse(family.Prefix, info, family.Brand, found.Read, family.WayKind(found.Way) ?? family.Kind(shape) ?? DeviceKind.Other,
            found.Read.Model ?? family.DisplayName(shape))];
    }

    // One read as its family declares it (BrandWay): its frames before, its gate, the request and the answer, its charging
    // question, its frames after. Null when it was not answered; a report the collection refuses throws (Family counts it as
    // not answered).
    // A read with MinIntervalMs: asked once in that time, answered or not; between, its last answer stands (none if it gave none).
    private static readonly Dictionary<string, (long At, BatteryRead? Read)> Spaced = new(StringComparer.OrdinalIgnoreCase);
    private static BatteryRead? Run(HidInfo info, BrandWay way)
    {
        string spacedKey = info.Path + "|" + way.Name;
        if (way.MinIntervalMs > 0)
            lock (Spaced)
                if (Spaced.TryGetValue(spacedKey, out var last) && Environment.TickCount64 - last.At < way.MinIntervalMs) return last.Read;
        BatteryRead? read = null;
        try { read = RunNow(info, way); }
        finally
        {
            if (way.MinIntervalMs > 0)
                lock (Spaced)
                {
                    long now = Environment.TickCount64;
                    // Entries whose interval has long passed (a collection gone, its path new) are let go.
                    if (Spaced.Count > 64) foreach (var (key, (at, _)) in Spaced.ToList()) if (now - at > 3_600_000) Spaced.Remove(key);
                    Spaced[spacedKey] = (now, read);
                }
        }
        return read;
    }

    private static BatteryRead? RunNow(HidInfo info, BrandWay way)
    {
        using var device = new HidDevice(info) { StripZero = way.StripZero };
        bool feature = way.Transport is WayTransport.Feature or WayTransport.FeatureListen or WayTransport.FeatureGet;
        void Send(byte[] frame)
        {
            if (!feature) { device.Write(frame); return; }
            if (!device.SetFeature(frame)) throw new IOException("The feature report was refused.");
        }
        int inputLength = Math.Max(2, info.InputLength);
        // One question (the gate, the request or the charging question) and its answer, as the read's transport has it
        // (BrandWay.Step); parse gives null for any other report.
        T? Ask<T>(byte[] question, Func<byte[], T?> parse) where T : struct
        {
            switch (way.Step)
            {
                case WayStep.SetThenGet:
                {
                    Send(question);
                    Thread.Sleep(way.GapMs);
                    return device.GetFeature(question[0], way.GetLength(question, device.FeatureLength)) is { } reply ? parse(reply) : null;
                }
                case WayStep.Get:
                    return device.GetFeature(question[0], way.GetLength(question, device.FeatureLength)) is { } got ? parse(got) : null;
                case WayStep.WriteThenFetch:
                    return GetInputExchange.Run(() => device.GetInput(way.ReplyId, inputLength), () => Send(question), parse, way.TimeoutMs, way.GapMs,
                        Thread.Sleep, () => Environment.TickCount64);
                default:
                {
                    Action send = way.Step == WayStep.Listen ? () => { } : () => Send(question);
                    return Hid.Transact<object>([device], send, r => parse(r) is { } value ? (object)value : null, way.TimeoutMs) is T answer ? answer : null;
                }
            }
        }
        try
        {
            foreach (var frame in way.Before) { Send(frame); Thread.Sleep(way.GapMs); }
            if (way.Transport == WayTransport.Converse)
            {
                if (way.Converse is not { } converse) return null;
                device.Flush();
                return converse(new Exchange(info.Path, device));
            }
            // The gate the same way as the request: a feature read's gate is set and got back as a feature report.
            if (way.Gate is { Length: > 0 } gate && way.Gated is { } gated)
            {
                if (Ask(gate, gated) is not { } linked) return null;
                if (!linked) return new BatteryRead(null, Asleep: true);
            }
            BatteryRead? read = null;
            for (int attempt = 0; attempt < Math.Max(1, way.Attempts) && read is null; attempt++)
            {
                if (attempt > 0) Thread.Sleep(way.GapMs);
                read = Ask(way.Request, way.Parse);
            }
            // The charging question only once the level came, and never where nothing is to be sent.
            if (read is { Percent: not null } level && way.Then is { Length: > 0 } then && way.Charging is { } charging && way.Transport != WayTransport.Listen)
            {
                bool? state = null;
                try { state = Ask(then, charging); }
                catch (Exception error) when (error is System.ComponentModel.Win32Exception or TimeoutException or IOException) { }
                read = BrandWay.WithCharging(level, state);
            }
            // The model behind the collection (BrandWay.Identify): asked once the level came, kept for the run, put on every
            // reading after.
            if (way.Identify is { Length: > 0 } identify && way.Identity is { } identity && way.Transport is not (WayTransport.Listen or WayTransport.Converse)
                && read is { } got)
            {
                var known = Identities.GetValueOrDefault(info.Path);
                if (known.Name is null && known.Tries < BrandWay.IdentifyTries && got.Percent is not null)
                {
                    string? name = null;
                    // An answer that names no model ("") is kept too: it is not asked again.
                    try { name = Ask(identify, r => identity(r) is { } n ? new Named(n) : (Named?)null)?.Name; }
                    catch (Exception error) when (error is System.ComponentModel.Win32Exception or TimeoutException or IOException) { }
                    known = (name, known.Tries + 1);
                    Identities[info.Path] = known;
                }
                if (known.Name is { Length: > 0 } model) read = got with { Model = model };
            }
            return read;
        }
        finally
        {
            foreach (var frame in way.After) try { Send(frame); } catch (Exception error) when (error is System.ComponentModel.Win32Exception or TimeoutException or IOException) { }
        }
    }

    // The models BrandWay.Identify found, by collection path, and how many times it was asked there (this run).
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string? Name, int Tries)> Identities = new(StringComparer.OrdinalIgnoreCase);
    private readonly record struct Named(string Name);

    // A collection as a Converse read talks to it.
    private sealed class Exchange(string key, HidDevice device) : IHidExchange
    {
        public string Key => key;
        public void Write(byte[] report) => device.Write(report);
        public byte[]? Read(int timeoutMs) => device.Read(Math.Max(1, timeoutMs));
    }

    // MCHOSE on its own vendor id 0x3837: the reads Dongles.MchoseReads gives the collection (by its shape and the report ids it
    // declares), in that order, through Family.
    private static string WayName(Dongles.MchoseRead read) => "mchose." + read.ToString().ToLowerInvariant();
    private static IEnumerable<DeviceBattery> Mchose(HidInfo info, HashSet<string> claimed)
    {
        var reads = Dongles.MchoseReads(info.Product, info.ProductName, info.UsagePage, info.Usage, info.FeatureLength, info.OutputLength, info.OutputIds, info.FeatureIds,
                info.InputIds)
            .ToDictionary(WayName);
        if (Family(info, [.. reads.Keys], way => MchoseAsk(info, reads[way])) is not { } found) return [];
        claimed.Add(info.Path);
        var kind = Dongles.MchoseKind(info.Product, info.ProductName) is { } named and not DeviceKind.Other ? named
            : reads[found.Way] == Dongles.MchoseRead.Audio ? DeviceKind.Headphones : DeviceKind.Mouse;
        // Headsets keep the key the X9 has always had; the prefix is the one the kind gave before the product hints that came
        // later (Dongles.MchoseKind legacy), so no device's key changes with them.
        var keyed = Dongles.MchoseKind(info.Product, info.ProductName, legacy: true) is { } old and not DeviceKind.Other ? old
            : reads[found.Way] == Dongles.MchoseRead.Audio ? DeviceKind.Headphones : DeviceKind.Mouse;
        string prefix = keyed is DeviceKind.Headphones or DeviceKind.Earbuds ? "headset" : "mchose";
        return [Mouse(prefix, info, "MCHOSE", found.Read, kind, found.Model)];
    }

    // The Qhw command's sequence number, one more on every request (the first 0), as myfinder-device-battery's
    // mchose_qhw_keyboard.py counts it (AGPL; facts only).
    private static int _qhwSequence = -1;
    private static Func<(byte[] Request, Func<byte[], BatteryRead?> Parse)> Fixed(byte[] request, Func<byte[], BatteryRead?> parse) => () => (request, parse);

    // One of MCHOSE's reads on one collection; null when it was not answered.
    private static (BatteryRead Read, string? Model)? MchoseAsk(HidInfo info, Dongles.MchoseRead read)
    {
        switch (read)
        {
            case Dongles.MchoseRead.Realtek:
                return RealtekAsk(info) is { } realtek ? (realtek.Read, Dongles.MchoseRealtekModel(realtek.Model)) : null;
            case Dongles.MchoseRead.Gmouse:
            {
                using var device = new HidDevice(info) { StripZero = true };
                // The G3 V2's receiver: asked whether its mouse is online first (Dongles.G3V2Online).
                if (info.Product == Dongles.MchoseG3V2)
                {
                    // No answer to it is no reason to stop: the battery read itself is measured on the G3 V2 (vigil-watt).
                    var state = Hid.Transact<object>([device], () => device.Write(Dongles.G3V2OnlineRequest()), r => Dongles.G3V2Online(r) is { } s ? s : null, 550) as int?;
                    if (state == 1) return (new(null, Asleep: true), null);
                    if (state is not (null or 0 or 2)) return null;
                }
                return Hid.Transact<object>([device], () => device.Write(Dongles.GmouseRequest()), r => Dongles.GmouseBattery(r) is { } b ? b : null, 800) is BatteryRead battery
                    ? (battery, null) : null;
            }
            default:
            {
                // Status, Audio, the keyboards' configuration read and the Qhw command: twice, 400 ms each (HaloBattery's budget);
                // the BY keyboards' 13 4A read once, for 1500 ms (the time mchose-battery-tray gives it); the 0x4D frame once, for
                // 1500 ms. The configuration read is on reports without an id, so the id is dropped from its answers. The Qhw
                // command carries a new sequence number on every request.
                Func<byte[], BatteryRead?> status = Dongles.MchoseStatusHeadsets.Contains(info.Product) ? Dongles.MchoseHeadsetStatus : Dongles.MchoseStatus;
                var (next, attempts, timeout) = read switch
                {
                    Dongles.MchoseRead.Status => (Fixed(Dongles.MchoseStatusRequest(), status), 2, 400),
                    Dongles.MchoseRead.Audio => (Fixed(Dongles.MchoseAudioRequest(), Dongles.MchoseAudio), 2, 400),
                    Dongles.MchoseRead.Config => (Fixed(Dongles.MchoseConfigRequest(), Dongles.MchoseConfig), 2, 400),
                    Dongles.MchoseRead.Qhw => ((Func<(byte[], Func<byte[], BatteryRead?>)>)(() =>
                    {
                        byte sequence = (byte)Interlocked.Increment(ref _qhwSequence);
                        return (Dongles.MchoseQhwRequest(sequence), r => Dongles.MchoseQhw(r, sequence));
                    }), 2, 400),
                    // 3837:201B is the G87 V2 1K by M HUB's device table, so its model is known.
                    Dongles.MchoseRead.By => (Fixed(Dongles.MchoseKeyboardRequest(), r => Dongles.MchoseKeyboardBattery(r, modelKnown: true)), 1, 1500),
                    // Asked once and waited on for 1.5 s: the receiver answers about a second later (measured upstream, as
                    // myfinder-device-battery's upstream-protocols.md gives it; AGPL, facts only), and asking again would flush
                    // that answer before it came.
                    _ => (Fixed(Dongles.MchoseRequest(), Dongles.MchoseBattery), 1, 1500)
                };
                using var device = new HidDevice(info) { StripZero = read is Dongles.MchoseRead.Config };
                for (int attempt = 0; attempt < attempts; attempt++)
                {
                    if (attempt > 0) Thread.Sleep(30);
                    var (request, parse) = next();
                    if (Hid.Transact<object>([device], () => device.Write(request), r => parse(r) is { } b ? b : null, timeout) is BatteryRead battery) return (battery, null);
                }
                return null;
            }
        }
    }

    // AJAZZ AJ179: WriteFile interrupt OUT (report-id 0 + 32-byte 0x10), read until an info or online status frame.
    // The receiver answers 0x10 while the mouse sleeps and still carries the last battery — mark Asleep, never invent 0 %.
    private static IEnumerable<DeviceBattery> Ajazz(HidInfo info, HashSet<string> claimed)
    {
        using var device = new HidDevice(info) { StripZero = true };
        var reading = Hid.Transact<object>([device], () => device.Write(Dongles.AjazzInfoRequest()), r =>
        {
            if (Dongles.AjazzParseInfo(r) is { } infoReply) return infoReply;
            // A passive 0xC0 while waiting: only take it when the mouse is online and the battery byte is valid.
            if (Dongles.AjazzParseStatus(r) is { Online: true, Percent: { } percent } status)
                return new Dongles.AjazzInfo(percent, status.Charging, Connected: true, DeviceId: "");
            return null;
        }, 1500);
        bool cable = info.Vendor == Dongles.AjazzWiredVendor && Dongles.IsAjazzWired(info.Product);
        if (reading is not Dongles.AjazzInfo parsed || Dongles.AjazzBattery(parsed, cable) is not { } battery) return [];
        claimed.Add(info.Path);
        string name = Dongles.AjazzModel(parsed.DeviceId) ?? (parsed.DeviceId.Length > 0 ? parsed.DeviceId : NameOf(info, "AJAZZ"));
        return [Mouse("ajazz", info, "AJAZZ", battery, preferredName: name)];
    }

    // The Compx frame on its own 17-byte collection (Dongles.CompxFramed): written, and answered on the input report. A mouse
    // asleep behind its receiver does not answer at all.
    private static IEnumerable<DeviceBattery> CompxFramed(HidInfo info, HashSet<string> claimed)
    {
        using var device = new HidDevice(info);
        var read = Hid.Transact<object>([device], () => device.Write(Dongles.CompxRequest(0x04)), r => Dongles.CompxFrame(r, info.Vendor == Dongles.PulsarVendor) is { } b ? b : null, 600);
        if (read is not BatteryRead battery) return [];
        claimed.Add(info.Path);
        // An ATK mouse listed from ATK HUB was read with BitMouse on its 0xFF05 collection before (key "atk:"); it keeps that key
        // whichever of its collections answers, so its settings stay and it is one device.
        string prefix = info.Vendor == Dongles.AtkVendor && Dongles.IsCompxOfficial(info.Vendor, info.Product) ? "atk" : "compx";
        return [Mouse(prefix, info, Dongles.CompxName(info.Vendor, info.Product), battery, Dongles.CompxKind(info.Vendor, info.Product))];
    }

    // The Compx frame split over two collections (Dongles.CompxSplit): set as a feature report on the command collection this
    // is, and answered on the receiver's reply collection (its sibling of the same device). The receiver that answers from a
    // cache is asked whether its mouse is online first; offline, the mouse is asleep. One read, through Family (the read
    // memory), as the brand families are.
    private static IEnumerable<DeviceBattery> CompxSplit(HidInfo info, HashSet<string> claimed)
    {
        if (Dongles.CompxSplitFind(info.Vendor, info.Product) is not { } model) return [];
        string group = info.Group;
        var replyInfo = _passInfos.FirstOrDefault(other => other.Vendor == info.Vendor && other.Product == info.Product && other.Group == group
            && Dongles.CompxSplitReply(other.UsagePage, other.Usage, other.InputLength));
        if (replyInfo is null) return [];
        if (Family(info, ["compx.split"], _ => SplitAsk(model, info, replyInfo) is { } read ? (read, null) : null) is not { } found) return [];
        claimed.Add(info.Path); claimed.Add(replyInfo.Path);
        return [Mouse("compx", info, model.Name, found.Read)];
    }
    private static BatteryRead? SplitAsk(Dongles.CompxSplitModel model, HidInfo command, HidInfo reply)
    {
        using var writer = new HidDevice(command);
        using var reader = new HidDevice(reply);
        void Send(byte code) { if (!writer.SetFeature(Dongles.CompxRequest(code))) throw new IOException("The feature report was refused."); }
        if (model.Online && Hid.Transact<object>([reader], () => Send(0x03), r => Dongles.CompxSplitOnline(r) is { } online ? online : null, 500) is not true)
            return new(null, Asleep: true);
        return Hid.Transact<object>([reader], () => Send(0x04), r => Dongles.CompxSplitBattery(model, r) is { } read ? read : null, 600) is BatteryRead battery ? battery : null;
    }

    // The 0x83 exchange (Dongles.F83): the request set once, the reply got back until it comes (HaloBattery's 34 ms, then up to
    // fifteen reads 50 ms apart; WLmouse's web driver waits 100 ms and re-sends on 0xA2; LAMZU's Aurora web driver waits 100 ms
    // and re-sends up to 5 times on any non-0xA1 reply). A collection that refuses the request is not the one.
    private static IEnumerable<DeviceBattery> F83(HidInfo info, HashSet<string> claimed)
    {
        if (Dongles.F83Find(info.Vendor, info.Product) is not { } model) return [];
        bool wlmouse = Dongles.IsWlmouseF83(model), lamzu = Dongles.IsLamzuF83(model);
        HidDevice Open()
        {
            if (wlmouse) return new HidDevice(info);
            try { return new HidDevice(info); }
            catch (System.ComponentModel.Win32Exception) { return new HidDevice(info, readWrite: false); }
        }
        using var device = Open();
        var request = Dongles.F83Request(model);
        BatteryRead? read = null;
        if (device.SetFeature(request))
        {
            Thread.Sleep(wlmouse || lamzu ? 100 : 34);
            int resends = 0;
            for (int attempt = 0; attempt < 15 && read is null; attempt++)
            {
                if (attempt > 0) Thread.Sleep(wlmouse ? 60 : 50);
                var reply = device.GetFeature(0, Math.Max(65, device.FeatureLength));
                if (reply is null) continue;
                read = Dongles.F83Battery(model, reply);
                if (read is null && wlmouse && resends < 4 && reply.Length > 1 && (reply[0] == 0xA2 || reply[1] == 0xA2))
                {
                    device.SetFeature(request);
                    Thread.Sleep(80);
                    resends++;
                }
                else if (read is null && lamzu && resends < 5 && reply.Length > 1 && reply[0] != 0xA1 && reply[1] != 0xA1)
                {
                    device.SetFeature(request);
                    Thread.Sleep(60);
                    resends++;
                }
            }
        }
        if (wlmouse && read is null && info.InputLength > 0)
        {
            long deadline = Environment.TickCount64 + 500;
            while (read is null)
            {
                long left = deadline - Environment.TickCount64;
                if (left <= 0) break;
                var pkt = device.Read((int)left);
                if (pkt is null) break;
                read = Dongles.WlmouseHeartbeat(pkt);
            }
        }
        if (read is not { } battery) return [];
        claimed.Add(info.Path);
        return [Mouse("f83", info, model.Name, battery, preferredName: model.BrandOnly ? null : model.Name)];
    }

    private static IEnumerable<DeviceBattery> Nordic(HidInfo info, HashSet<string> claimed)
    {
        if (Dongles.NinjutsoLegacy(info.Product, info.ProductName, info.Usage, info.FeatureLength, info.FeatureSizes)) return NinjutsoLegacy(info, claimed);
        bool cable = Dongles.IsNordicCable(info.Product);
        bool sprime = Dongles.IsSprime(info.Product);
        return Feature(info, claimed, sprime ? "sprime" : "nordic", sprime ? "Sprime PM1" : "Ninjutso Sora V2",
            Dongles.NordicRequest(32), 90, reply => Dongles.NordicBattery(reply, cable));
    }
    // The Sora V2's legacy settings read (Dongles.NinjutsoLegacy): the profile from report 5, asked a second time only when a
    // well-formed reply names none, then that profile's settings from report 4. A failed request is not repeated.
    private static IEnumerable<DeviceBattery> NinjutsoLegacy(HidInfo info, HashSet<string> claimed)
    {
        using var device = new HidDevice(info);
        int? profile = null;
        for (int attempt = 0; attempt < 2 && profile is not (>= 1 and <= 255); attempt++)
        {
            if (!device.SetFeature(Dongles.NinjutsoProfileRequest())) return [];
            Thread.Sleep(15);
            profile = device.GetFeature(0x05, Dongles.NinjutsoProfileLength) is { } reply ? Dongles.NinjutsoProfile(reply) : null;
            if (profile is null) return [];
        }
        if (profile is not (>= 1 and <= 255) || !device.SetFeature(Dongles.NinjutsoSettingsRequest((byte)profile))) return [];
        Thread.Sleep(90);
        if (device.GetFeature(0x04, Dongles.NinjutsoSettingsLength) is not { } settings || Dongles.NinjutsoSettingsBattery(settings) is not { } battery) return [];
        claimed.Add(info.Path);
        return [Mouse("nordic", info, Dongles.NinjutsoLegacyName, battery)];
    }
    private static IEnumerable<DeviceBattery> Lingbao(HidInfo info, HashSet<string> claimed)
        => Feature(info, claimed, "lingbao", Dongles.LingbaoFallbackName, Dongles.LingbaoRequest(), 50, Dongles.LingbaoBattery);

    // ATK's N9 Pro and N9 Ultra: read on the serial port of the device whose consumer collection this is (AtkHeadsets.Serial*),
    // through Family so a read that goes wrong is never sent again. Nothing is sent to the HID collection.
    private static IEnumerable<DeviceBattery> AtkSerial(HidInfo info, HashSet<string> claimed)
    {
        var ports = UsbSerial.Ports(info.Vendor, info.Product);
        if (ports.Count == 0) return [];
        if (Family(info, ["atk.n9-serial"], _ => ports.Select(port => UsbSerial.Exchange(port, AtkHeadsets.SerialBaud, AtkHeadsets.SerialRequest(),
                AtkHeadsets.SerialPacket, AtkHeadsets.SerialBattery, 1500)).FirstOrDefault(read => read is not null) is { } read ? (read, null) : null) is not { } found)
            return [];
        claimed.Add(info.Path);
        string name = AtkHeadsets.SerialProducts.First(p => p.Product == info.Product).Name;
        return [Mouse("atk-headset", info, name, found.Read, DeviceKind.Headphones, name)];
    }

    // EPOS's GSP 370: read on its dongle's serial port (Epos.Serial*), through Family; nothing is sent to the HID collection.
    private static IEnumerable<DeviceBattery> EposSerial(HidInfo info, HashSet<string> claimed)
    {
        var ports = UsbSerial.Ports(info.Vendor, info.Product);
        if (ports.Count == 0) return [];
        if (Family(info, ["epos.gsp370-serial"], _ => ports.Select(port => UsbSerial.AskStream<BatteryRead>(port, Epos.SerialBaud, Epos.SerialRequest(),
                Epos.SerialBattery, Epos.SerialSettleMs, 2000)).FirstOrDefault(read => read is not null) is { } read ? (read, null) : null) is not { } found)
            return [];
        claimed.Add(info.Path);
        string name = Epos.SerialProducts.First(p => p.Product == info.Product).Name;
        return [Mouse("epos", info, name, found.Read, DeviceKind.Headphones, name)];
    }

    // MCHOSE's 7 series on 0x5253 (the RealTek exchange alone; MCHOSE's other reads are for 0x3837).
    private static IEnumerable<DeviceBattery> MchoseRealtek(HidInfo info, HashSet<string> claimed)
    {
        if (RealtekAsk(info) is not { } answer) return [];
        claimed.Add(info.Path);
        return [Mouse("mchose", info, "MCHOSE", answer.Read, preferredName: Dongles.MchoseRealtekModel(answer.Model))];
    }

    // The RealTek exchange: the short report first, then the long one (only those the collection declares, when its report ids
    // are known), each asked afresh before every read. A reply that says the mouse is asleep is kept while the other asks go on
    // (an awake mouse's answer comes in about one exchange in two), and stands only when none gives a level.
    private static (BatteryRead Read, int Model)? RealtekAsk(HidInfo info)
    {
        if (info.Vendor == Dongles.MchoseVendor && info.Product == Dongles.MchoseA5V2Receiver) return A5V2Ask(info);
        using var device = new HidDevice(info);
        (BatteryRead Read, int Model)? asleep = null;
        foreach (bool longReport in new[] { false, true })
        {
            var request = Dongles.MchoseRealtekRequest(longReport);
            if (info.FeatureIds.Count > 0 && !info.FeatureIds.Contains(request[0])) continue;
            for (int attempt = 0; attempt < 4; attempt++)
            {
                if (!device.SetFeature(request)) break;
                Thread.Sleep(120);
                if (device.GetFeature(request[0], Math.Max(request.Length, device.FeatureLength)) is not { } reply || Dongles.MchoseRealtekBattery(reply, info.Vendor) is not { } answer) continue;
                if (!answer.Read.Asleep) return answer;
                asleep = answer;
            }
        }
        return asleep;
    }

    // The A5 V2 Ultra's receiver 3837:100C (Dongles.MchoseA5V2*): report 0x11 set, 90 ms, got back, up to 20 rounds within
    // 2 s; a reading as soon as two answers in a row decode the same, else the last answer when the rounds or the time run
    // out. A round whose get fails or whose answer is none starts the pair afresh; a set that is refused ends the read.
    private static (BatteryRead Read, int Model)? A5V2Ask(HidInfo info)
    {
        if (Dongles.MchoseA5V2Request(info.FeatureLength) is not { } request) return null;
        using var device = new HidDevice(info);
        long deadline = Environment.TickCount64 + Dongles.MchoseA5V2BudgetMs;
        byte[]? previous = null, last = null;
        for (int round = 0; round < Dongles.MchoseA5V2Rounds; round++)
        {
            if (Environment.TickCount64 >= deadline || !device.SetFeature(request)) break;
            if (deadline - Environment.TickCount64 < Dongles.MchoseA5V2WaitMs) break;
            Thread.Sleep(Dongles.MchoseA5V2WaitMs);
            byte[]? reply = null;
            try { reply = device.GetFeature(0x11, request.Length); }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception or TimeoutException or IOException) { }
            if (reply is null || Dongles.MchoseA5V2Payload(reply) is not { } payload) { previous = null; continue; }
            if (previous is not null && payload.AsSpan().SequenceEqual(previous)) return Dongles.MchoseA5V2Battery(payload);
            previous = last = payload;
        }
        return last is null ? null : Dongles.MchoseA5V2Battery(last);
    }

    // The MCHOSE keyboards on 41E4:2001 and 41E4:2004 (Dongles.MchoseKeyboardRequest): the command written, the answer read off the input
    // reports, given the 1.5 seconds mchose-battery-tray waits for it. Before that, the identity request 13 05 that the
    // 3554:FA09 receivers take (Dongles.AulaIdentity), waited on for 500 ms: M HUB names the keyboard behind 41E4:2001 the same
    // way (myfinder-device-battery's upstream-protocols.md, AGPL; facts only). An answer is kept for 30 minutes (another
    // keyboard may be paired to the receiver since); an unanswered request is asked again after a minute, then twice as long
    // each time up to 30 minutes, as myfinder-device-battery backs off. An MCHOSE keyboard it names is shown by that name, its
    // charging read as M HUB reads it; any other by the receiver's own name, the high nibble of its flags charging.
    private sealed record KeyboardIdentity(string? Model, bool Answered, long Next, long Wait);
    private const long IdentityKeptMs = 30 * 60_000, IdentityFirstWaitMs = 60_000;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, KeyboardIdentity> MchoseKeyboardModels = new(StringComparer.OrdinalIgnoreCase);
    private static IEnumerable<DeviceBattery> MchoseKeyboard(HidInfo info, HashSet<string> claimed)
    {
        using var device = new HidDevice(info);
        long now = Environment.TickCount64;
        MchoseKeyboardModels.TryGetValue(info.Path, out var identity);
        if (identity is null || now >= identity.Next)
        {
            if (Hid.Transact<object>([device], () => device.Write(Dongles.AulaRequest(0x05)), r => Dongles.AulaIdentity(r) is { } named ? named : null, 500)
                is ValueTuple<string?, bool> answer)
                identity = new(answer.Item1, true, now + IdentityKeptMs, IdentityFirstWaitMs);
            else
            {
                long wait = identity is { Answered: false } ? identity.Wait : IdentityFirstWaitMs;
                identity = new(identity?.Model, identity?.Answered ?? false, now + wait, Math.Min(wait * 2, IdentityKeptMs));
            }
            MchoseKeyboardModels[info.Path] = identity;
        }
        string? model = identity.Model;
        var read = Hid.Transact<object>([device], () => device.Write(Dongles.MchoseKeyboardRequest()),
            r => Dongles.MchoseKeyboardBattery(r, Dongles.IsMchoseModel(model)) is { } b ? b : null, 1500);
        if (read is not BatteryRead battery) return [];
        claimed.Add(info.Path);
        return [Mouse("mchose", info, "MCHOSE", battery, DeviceKind.Keyboard, model)];
    }

    private static IEnumerable<DeviceBattery> Gmouse(HidInfo info, HashSet<string> claimed)
    {
        // The 2255 receiver can answer for a VGN keyboard, an AJAZZ mouse or a MCHOSE G7.
        if (info.OutputIds.Contains(0xF0) && Dongles.N87Ids.Contains((info.Vendor, info.Product)))
        {
            var ways = AjazzDevices.GmouseWays(Shape(info)).ToDictionary(way => way.Name);
            if (Family(info, [.. ways.Keys], name => Run(info, ways[name]) is { } read ? (read, null) : null) is not { } found) return [];
            claimed.Add(info.Path);
            if (found.Way == AjazzDevices.N87Way.Name) return [Mouse("vgn", info, "VGN N87", found.Read, DeviceKind.Keyboard)];
            if (found.Way == AjazzDevices.G7Way.Name) return [Mouse("mchose", info, "MCHOSE", found.Read)];
            return [Mouse("ajazz", info, "AJAZZ", found.Read)];
        }
        using var device = new HidDevice(info) { StripZero = true };
        var read = Hid.Transact<object>([device], () => device.Write(Dongles.GmouseRequest()), r => Dongles.GmouseBattery(r) is { } b ? b : null, 800);
        if (read is not BatteryRead battery) return [];
        claimed.Add(info.Path);
        if (Dongles.IsAjazzGmouse(info.Vendor, info.Product)) return [Mouse("ajazz", info, "AJAZZ", battery)];
        return [Mouse("mchose", info, "MCHOSE", battery)];
    }

    // The NZXT dongle acknowledges first (4E E5), then answers; the acknowledgement is passed over.
    private static IEnumerable<DeviceBattery> Nzxt(HidInfo info, HashSet<string> claimed)
    {
        using var device = new HidDevice(info);
        var read = Hid.Transact<object>([device], () => device.Write(Dongles.NzxtRequest()), r => Dongles.NzxtBattery(r) is { } b ? b : null, 1500);
        if (read is not BatteryRead battery) return [];
        claimed.Add(info.Path);
        return [Mouse("nzxt", info, "NZXT Lift Elite", battery, preferredName: "NZXT Lift Elite")];
    }

    private static IEnumerable<DeviceBattery> StatusBlock(HidInfo info, HashSet<string> claimed, Dongles.StatusBlock kind)
    {
        using var device = new HidDevice(info);
        var read = Hid.Transact<object>([device], () => device.Write(Dongles.StatusBlockRequest(kind)), r => Dongles.StatusBlockBattery(kind, r) is { } b ? b : null, 700);
        if (read is not BatteryRead battery) return [];
        claimed.Add(info.Path);
        return kind == Dongles.StatusBlock.Cherry
            ? [Mouse("cherry", info, "CHERRY PIXIU75", battery, DeviceKind.Keyboard)]
            : [Mouse("hecate", info, "HECATE G5M Pro", battery)];
    }

    // ASUS: up to three asks, 300 ms each (as G-Helper asks), stopping at a command the firmware refuses; a headset is asked
    // for its charging state second.
    private static IEnumerable<DeviceBattery> ReadAsus(HidInfo info, HashSet<string> claimed)
    {
        if (Asus.Find(info.Vendor, info.Product) is not { } model) return [];
        using var device = new HidDevice(info);
        IReadOnlyList<PartBattery> parts = [];
        if (AskAsus(device, model, found => parts = found) is not { } battery) return [];
        claimed.Add(info.Path);
        return [Mouse("asus", info, model.Name, battery, Asus.Kind(model)) with { Parts = [.. parts.Select(part => part with { Charging = battery.Charging && part.Part != BatteryPart.Case })] }];
    }
    // parts: a Buds model's parts, taken from the answer that gave the level.
    private static BatteryRead? AskAsus(HidDevice device, Asus.Model model, Action<IReadOnlyList<PartBattery>>? parts = null)
    {
        object? reply = null;
        for (int attempt = 0; attempt < 3 && reply is null; attempt++)
            reply = Hid.Transact<object>([device], () => device.Write(Sized(device, Asus.Request(model))), r =>
            {
                var answer = Asus.Reply(model, r);
                if (answer is BatteryRead) parts?.Invoke(Asus.Parts(model, r));
                return answer;
            }, 300);
        if (reply is not BatteryRead battery) return null;
        if (Asus.ChargingRequest(model) is { } second
            && Hid.Transact<object>([device], () => device.Write(Sized(device, second)), r => Asus.Charging(model, r) is { } state ? state : null, 300) is true)
            battery = battery with { Charging = true };
        return battery;
    }
    // A request at the collection's own output length (65 bytes on the ASUS mice, 64 on a headset's or the Omni receiver's).
    private static byte[] Sized(HidDevice device, byte[] request) { Array.Resize(ref request, device.OutputLength); return request; }

    // The ROG Omni receiver: its pairing table on collection 1, then each paired model on its own channel (Asus.OmniTable).
    // Every collection of the receiver is claimed, whatever it answers.
    private static IEnumerable<DeviceBattery> ReadOmni(List<HidInfo> receiver, HashSet<string> claimed)
    {
        foreach (var each in receiver) claimed.Add(each.Path);
        HidInfo? Channel(int collection) => receiver.FirstOrDefault(info => info.Interface == Asus.OmniInterface && info.Collection == collection && info.OutputLength >= 64);
        if (Channel(Asus.OmniTableCollection) is not { } tableInfo) return [];
        IReadOnlyList<Asus.Model>? paired;
        using (var table = new HidDevice(tableInfo))
            paired = Hid.Transact<IReadOnlyList<Asus.Model>>([table], () => table.Write(Sized(table, Asus.OmniTableRequest())), Asus.OmniTable, 700);
        var found = new List<DeviceBattery>();
        foreach (var model in paired ?? [])
        {
            if (Channel(model.Collection) is not { } info) continue;
            try
            {
                using var device = new HidDevice(info);
                if (AskAsus(device, model) is not { } battery) continue;
                found.Add(new DeviceBattery(Key("asus", info) + $":{model.Product:X4}", model.Name, Asus.Kind(model), DeviceSource.Hid, battery.Percent)
                    { Charging = battery.Charging, Accuracy = battery.Accuracy, Asleep = battery.Asleep, Hardware = Devices.Hardware(info.Vendor, info.Product) });
            }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception or TimeoutException or IOException) { }
        }
        return found;
    }

    // Rapoo's first generation (Dongles.RapooGen1*; untested by us on a mouse): the query written as output report 0xBA, then
    // the input report got back every few milliseconds until it has gone busy and then answered; a request the receiver lost
    // (never busy within 100 ms) is sent again, as mousectl does, within 1.5 s in all.
    private static IEnumerable<DeviceBattery> RapooGen1(HidInfo info, HashSet<string> claimed)
    {
        using var device = new HidDevice(info);
        var request = Dongles.RapooGen1Request(cable: info.Product == 0x4431);
        long deadline = Environment.TickCount64 + 1500;
        for (int sends = 0; sends < 4 && Environment.TickCount64 < deadline; sends++)
        {
            device.Write(request);
            long sent = Environment.TickCount64;
            bool busy = false;
            while (Environment.TickCount64 < deadline)
            {
                Thread.Sleep(5);
                byte[]? reply;
                try { reply = device.GetInput(Dongles.RapooGen1Report, Math.Max(33, device.InputLength), 300); }
                catch (TimeoutException) { continue; }
                if (reply is null || Dongles.RapooGen1Status(reply) is not { } ok) continue;
                if (!ok) { busy = true; continue; }
                if (busy)
                {
                    if (Dongles.RapooGen1Battery(reply) is not { } battery) break;
                    claimed.Add(info.Path);
                    return [Mouse("rapoo", info, "Rapoo VT3 PRO", battery)];
                }
                if (Environment.TickCount64 - sent >= 100) break;
            }
        }
        return [];
    }

    // The rest of Rapoo's receivers (Dongles.RapooQueryCollection): the same query, its input report got once 100 ms later (as
    // MouseDock waits); busy or no answer, and the request is sent again, within 1.5 s in all.
    private static IEnumerable<DeviceBattery> RapooQuery(HidInfo info, HashSet<string> claimed)
    {
        using var device = new HidDevice(info);
        var request = Dongles.RapooGen1Request(cable: false);
        long deadline = Environment.TickCount64 + 1500;
        for (int sends = 0; sends < 4 && Environment.TickCount64 < deadline; sends++)
        {
            device.Write(request);
            Thread.Sleep(100);
            byte[]? reply;
            try { reply = device.GetInput(Dongles.RapooGen1Report, device.InputLength, 300); }
            catch (TimeoutException) { continue; }
            if (reply is not null && Dongles.RapooGen1Status(reply) == true && Dongles.RapooGen1Battery(reply) is { } battery)
            {
                claimed.Add(info.Path);
                return [Mouse("rapoo", info, "Rapoo Mouse", battery, preferredName: Pushes.RapooMice.GetValueOrDefault(info.Product))];
            }
        }
        return [];
    }

    private static IEnumerable<DeviceBattery> SteelSeriesMouse(HidInfo info, HashSet<string> claimed)
    {
        if (SteelSeriesMice.Find(info.Vendor, info.Product) is not { } model) return [];
        using var device = new HidDevice(info);
        var read = Hid.Transact<object>([device], () => device.Write(SteelSeriesMice.Request(model)), r => SteelSeriesMice.Battery(model, r) is { } b ? b : null, 600);
        if (read is not BatteryRead battery) return [];
        claimed.Add(info.Path);
        return [Mouse("steelseries", info, model.Name, battery) with { Source = DeviceSource.SteelSeries }];
    }

    // ----- The standard battery usages -----

    private static DeviceBattery? ReadUsage(HidInfo info)
    {
        using var device = new HidDevice(info, readWrite: false);
        return StandardBattery(info, field => Hid.BatteryValue(device, field, info));
    }

    internal static DeviceBattery? StandardBattery(HidInfo info, Func<HidBatteryField, int?> read)
    {
        BatteryReportType? timedOut = null;
        int? percent = null;
        bool? charging = null;
        foreach (var battery in info.BatteryFields)
        {
            if (battery.Type == timedOut || (battery.Charging ? charging.HasValue : percent.HasValue)) continue;
            int? raw;
            try { raw = read(battery); }
            catch (TimeoutException) { timedOut = battery.Type; continue; }
            if (raw is not { } value) continue;
            if (battery.Charging)
            {
                if (value is 0 or 1) charging = value == 1;
            }
            else percent = HidBattery.Percent(value, battery.Min, battery.Max);
        }
        if (percent is null && charging != true)
        {
            if (timedOut is not null) throw new TimeoutException();
            return null;
        }
        var cable = UsbCable(info);
        var kind = cable?.Kind ?? Devices.Named(info.ProductName) ?? (info.UsagePage, info.Usage) switch
        {
            (0x01, 0x06) => DeviceKind.Keyboard, (0x01, 0x02) => DeviceKind.Mouse, (0x01, 0x04 or 0x05) => DeviceKind.Controller, (0x0D, _) => DeviceKind.Pen, _ => DeviceKind.Other
        };
        return new DeviceBattery(Key("hid", info), cable?.Model ?? NameOf(info, Devices.KindName(kind)), kind, DeviceSource.Hid, percent)
            { Charging = charging == true, Hardware = Devices.Hardware(info.Vendor, info.Product), Address = AddressOf(info) };
    }

    // ----- Logitech HID++ (device-battery-viewer's LogitechHidpp, ported) -----

    // A receiver's or a cabled device's HID++ channel: the long collection sends and receives, the short one only receives (HID++
    // 1.0 errors come short). Device slots it has found are kept with their feature indices, name, kind and key, so a later
    // reading costs one request.
    private sealed class LogitechReader
    {
        // Legacy: a HID++ 1.0 device, read through its registers. Empty: the receiver said nothing is paired in the slot
        // (Hidpp.PingError.Empty); only the key and last reading of the device that was there are kept.
        // Hardware: the receiver's or cable's vendor and product, which the read switch stops (DeviceReadSwitches).
        // Asleep: its last ping went unanswered or its link was lost, so a pass that leaves it alone (DeviceUse) shows it asleep.
        private sealed class Slot { public string Key = "", Name = "", Hardware = ""; public bool Legacy, Empty, Asleep; public DeviceKind Kind = DeviceKind.Other; public readonly Dictionary<int, byte> Features = []; public DeviceBattery? Last; public long LastAt; }
        // A device that sleeps between readings (a mouse left alone) keeps its last level this long, as asleep and not charging: a
        // device that charges on its cable is powered and answers, so a reading taken while it charged (a mouse just unplugged,
        // which sleeps at once) does not say it still does.
        private const long Asleep = 10 * 60_000;
        private static DeviceBattery? Remembered(Slot? slot) => slot?.Last is { } last && Environment.TickCount64 - slot.LastAt < Asleep ? last with { Charging = false, Asleep = true } : null;
        private readonly Dictionary<string, Slot> _known = [];
        // The slots whose last ping went unanswered (asleep), pinged with the short wait until they answer (Hidpp.PingTimeout).
        private readonly HashSet<string> _silent = [];
        public void Clear() { _known.Clear(); _silent.Clear(); }
        // The receiver (its collections' group) a device was last read through, by the device's key.
        public string? Receiver(string key) => _known.FirstOrDefault(pair => pair.Value.Key == key).Key is { } slot ? slot[..slot.LastIndexOf('|')] : null;

        // The receivers and cabled devices the last Read went through, for the event listener (HidppEvents).
        public List<HidppEvents.Group> Groups { get; } = [];

        // atOnce: every device is asked whatever its use, as is one whose link just came up (linked) or whose reading was just turned
        // on (turnedOn); otherwise a device read before is asked only once it has been used since it was last asked (DeviceUse).
        // Alone on its receiver, any use of the receiver counts; beside devices of other kinds, only its own kind's (DeviceUses.Among):
        // a mouse's pointer input, a keyboard's keys.
        public IEnumerable<DeviceBattery> Read(List<HidInfo> collections, HashSet<string> claimed, bool atOnce = true, IReadOnlySet<(string Group, byte Index)>? linked = null, IReadOnlySet<string>? turnedOn = null)
        {
            var found = new List<DeviceBattery>();
            var shorts = collections.Where(info => info.UsagePage == 0xFF00 && info.Usage == 0x0001).GroupBy(info => info.Group).ToDictionary(g => g.Key, g => g.First());
            Groups.Clear();
            // A headset's one collection is its long one (Hidpp.HeadsetCollection); it has no short one.
            foreach (var longInfo in collections.Where(info => info.UsagePage == 0xFF00 ? info.Usage == 0x0002 : Hidpp.HeadsetCollection(info.Product, info.UsagePage, info.Usage, info.InputLength, info.OutputIds)))
            {
                string group = longInfo.Group;
                shorts.TryGetValue(group, out var shortInfo);
                // A G headset's dongle (its one HID++ collection) is its headset's alone, whatever its name says: only slot 0xFF.
                bool receiver = longInfo.UsagePage == 0xFF00 && Hidpp.IsReceiver(longInfo.Product, longInfo.ProductName);
                Groups.Add(new HidppEvents.Group(group, longInfo, shortInfo, receiver));
                Channel channel;
                try { channel = new Channel(longInfo, shortInfo); }
                catch { continue; }
                using (channel)
                {
                    claimed.Add(longInfo.Path); if (shortInfo is not null) claimed.Add(shortInfo.Path);
                    var use = new Use(DeviceUse.Of(longInfo.Path), [.. _known.Where(pair => pair.Key.StartsWith(group + "|", StringComparison.Ordinal) && !pair.Value.Empty).Select(pair => pair.Value.Kind)]);
                    bool switchedOn = turnedOn is { Count: > 0 } && turnedOn.Contains(Devices.Hardware(longInfo.Vendor, longInfo.Product));
                    foreach (var index in Hidpp.Indices(receiver))
                    {
                        DeviceBattery? device;
                        bool now = atOnce || switchedOn || linked is { Count: > 0 } && linked.Contains((group, index));
                        // A failed write or read (the receiver pulled out half way) costs this slot its reading, not the others'.
                        try { device = ReadOne(channel, group, index, longInfo, now, use); }
                        catch (Exception error) when (error is System.ComponentModel.Win32Exception or IOException or InvalidOperationException) { device = Remembered(_known.GetValueOrDefault(group + "|" + index)); }
                        // A device read on its cable and through its receiver is one entry: a reading it answered beats one kept
                        // from before (Remembered), whichever came first.
                        if (device is null) continue;
                        int same = found.FindIndex(known => known.Key == device.Key);
                        if (same < 0) found.Add(device);
                        else if (found[same].Asleep && !device.Asleep) found[same] = device;
                    }
                }
            }
            return found;
        }

        // The receiver as a physical device (DeviceUse.Of), and the kinds of the devices known on it.
        private sealed record Use(string? Device, List<DeviceKind> Kinds);

        private DeviceBattery? ReadOne(Channel channel, string group, byte index, HidInfo info, bool atOnce, Use use)
        {
            string slotKey = group + "|" + index;
            _known.TryGetValue(slotKey, out var slot);
            // A device read before and not used since it was last asked is sent nothing: it shows as it was, asleep if it was.
            if (slot is { Empty: false, Last: { } last } && DeviceUses.Among(slot.Kind, use.Kinds) is { } from)
            {
                if (atOnce) DeviceUse.Asked(use.Device, from, "logitech:" + slotKey);
                else if (!DeviceUse.Due(use.Device, from, "logitech:" + slotKey)) return slot.Asleep ? Remembered(slot) : last;
            }
            try
            {
                // Root's protocol version is the ping. A paired device asleep does not answer at all, which costs the ping's whole
                // wait: a slot that went silent is pinged with the short wait until it answers again.
                var version = channel.Request(index, 0x00, 1, [0, 0, 0x5A], Hidpp.PingTimeout(_silent.Contains(slotKey)));
                _silent.Remove(slotKey);
                if (version[0] < 2) return null;
            }
            catch (TimeoutException) { _silent.Add(slotKey); if (slot is not null) slot.Asleep = true; return Remembered(slot); }
            catch (HidppError error)
            {
                // An error is an answer: the receiver is awake and says why the slot gives none (Hidpp.Ping).
                _silent.Remove(slotKey);
                switch (Hidpp.Ping(error.Code))
                {
                    case Hidpp.PingError.Legacy:
                        // HID++ 1.0: the battery registers. Its slot is kept as a 2.0 device's is, so it counts as present and keeps
                        // its last reading through a missed one.
                        if (Registers(channel, index, info) is not { } read) return Remembered(slot is { Legacy: true } ? slot : null);
                        _known[slotKey] = new Slot { Key = read.Key, Name = read.Name, Legacy = true, Last = read, LastAt = Environment.TickCount64, Kind = read.Kind, Hardware = read.Hardware ?? "" };
                        return read;
                    case Hidpp.PingError.Empty:
                        // Nothing is paired here: what was known of the device goes, so one paired later is found afresh; its last
                        // reading stands as a silent device's does.
                        if (slot is not null) _known[slotKey] = slot = new Slot { Key = slot.Key, Hardware = slot.Hardware, Empty = true, Last = slot.Last, LastAt = slot.LastAt };
                        return Remembered(slot);
                    default:
                        // Paired but switched off or out of range (or another code): its last reading stands.
                        if (slot is not null) slot.Asleep = true;
                        return Remembered(slot);
                }
            }
            // A slot a HID++ 1.0 device held, or one the receiver said was empty, is found afresh.
            if (slot is { Legacy: true } or { Empty: true }) slot = null;
            var device = new Device(channel, index, slot ?? new Slot());
            try
            {
                if (slot is null)
                {
                    var identity = device.Call(Hidpp.DeviceInfo, 0);
                    string unit = identity is { Length: >= 5 } ? Convert.ToHexString(identity, 1, 4) : "";
                    // The G535 keeps the key it had when read through its register 0x0D (its product and slot), so its choices stay.
                    device.Slot.Key = "logitech:" + (unit.Length > 0 && unit != "00000000" && info.Product != Hidpp.G535 ? unit : $"{info.Product:X4}:{index}");
                    device.Slot.Hardware = Devices.Hardware(info.Vendor, info.Product);
                    string name = device.ReadName();
                    // A G headset without a name of its own or a product string has its model's (Hidpp.HeadsetName), and is a headset
                    // when it does not say what it is.
                    device.Slot.Name = name.Length > 0 ? name : info.ProductName.Length > 0 && index == 0xFF ? info.ProductName : Hidpp.HeadsetName(info.Product) ?? "Logitech #" + index;
                    device.Slot.Kind = device.ReadKind();
                    if (device.Slot.Kind == DeviceKind.Other && Hidpp.HeadsetName(info.Product) is not null) device.Slot.Kind = DeviceKind.Headphones;
                    _known[slotKey] = slot = device.Slot;
                }
                // No level: a device without a battery feature (a keyboard on a cable), never read, is not listed; a headset off or
                // not active keeps its last reading as a silent device does.
                if (device.ReadBattery() is not { } battery) return Remembered(slot);
                return Take(slot, battery);
            }
            catch (Exception error) when (error is TimeoutException or HidppError)
            {
                // The device fell asleep half way; its feature indices may have changed, so they are asked again next time.
                slot?.Features.Clear();
                if (slot is not null) slot.Asleep = true;
                return Remembered(slot);
            }
        }

        private static DeviceBattery Take(Slot slot, BatteryRead battery)
        {
            slot.Last = new DeviceBattery(slot.Key, slot.Name, slot.Kind != DeviceKind.Other ? slot.Kind : Devices.Named(slot.Name) ?? DeviceKind.Other, DeviceSource.Logitech, battery.Percent)
            { Charging = battery.Charging, Accuracy = battery.Accuracy, Hardware = slot.Hardware.Length > 0 ? slot.Hardware : null };
            slot.LastAt = Environment.TickCount64;
            slot.Asleep = false;
            return slot.Last;
        }

        // ----- What the devices send unasked (HidppEvents) -----

        // Each device slot's battery feature index and which feature it is (0x1004 or 0x1000; the voltage and headset features
        // send no event), as found by the reads so far.
        public Dictionary<(string Group, byte Index), (byte Feature, int Battery)> BatteryIndices()
        {
            var indices = new Dictionary<(string, byte), (byte, int)>();
            foreach (var (slotKey, slot) in _known)
            {
                if (slot.Legacy) continue;
                int bar = slotKey.LastIndexOf('|');
                if (!byte.TryParse(slotKey[(bar + 1)..], out var index)) continue;
                if (slot.Features.TryGetValue(Hidpp.UnifiedBattery, out var unified) && unified != 0) indices[(slotKey[..bar], index)] = (unified, Hidpp.UnifiedBattery);
                else if (slot.Features.TryGetValue(Hidpp.BatteryStatus, out var status) && status != 0) indices[(slotKey[..bar], index)] = (status, Hidpp.BatteryStatus);
            }
            return indices;
        }

        // A battery event's reading for the device in a slot; null for a slot not known.
        public DeviceBattery? Event(string group, byte index, int battery, byte[] parameters)
        {
            if (!_known.TryGetValue(group + "|" + index, out var slot) || slot.Legacy || slot.Empty || slot.Key.Length == 0) return null;
            var read = battery == Hidpp.UnifiedBattery ? Hidpp.Unified(parameters) : Hidpp.Status(parameters);
            return read is { } level ? Take(slot, level) : null;
        }

        // A device whose link the receiver reports lost: its last reading, asleep and not charging (as Remembered).
        public DeviceBattery? LinkLost(string group, byte index)
        {
            if (!_known.TryGetValue(group + "|" + index, out var slot) || slot.Last is not { } last) return null;
            slot.Asleep = true;
            return last with { Charging = false, Asleep = true };
        }

        // HID++ 1.0 devices: register 0x0D (the percentage), or 0x07 (a level in steps) where 0x0D gives none.
        private static DeviceBattery? Registers(Channel channel, byte index, HidInfo info)
        {
            BatteryRead? read = null;
            try { read = Hidpp.Mileage(channel.Register(index, 0x0D)); }
            catch (Exception error) when (error is TimeoutException or HidppError) { }
            if (read is null)
                try { read = Hidpp.Level(channel.Register(index, 0x07)); }
                catch (Exception error) when (error is TimeoutException or HidppError) { }
            if (read is not { } battery) return null;
            string name = index == 0xFF && info.ProductName.Length > 0 ? info.ProductName : "Logitech #" + index;
            return new DeviceBattery($"logitech:{info.Product:X4}:{index}", name, Devices.Named(name) ?? DeviceKind.Other, DeviceSource.Logitech, battery.Percent)
            { Charging = battery.Charging, Accuracy = battery.Accuracy, Hardware = Devices.Hardware(info.Vendor, info.Product) };
        }

        private sealed class HidppError(int code) : Exception($"HID++ error 0x{code:X2}") { public int Code { get; } = code; }

        private sealed class Channel : IDisposable
        {
            private readonly HidDevice _long;
            private readonly List<HidDevice> _all = [];
            public Channel(HidInfo longInfo, HidInfo? shortInfo)
            {
                _long = new HidDevice(longInfo); _all.Add(_long);
                if (shortInfo is not null) try { _all.Add(new HidDevice(shortInfo)); } catch { }
            }
            public void Dispose() { foreach (var device in _all) device.Dispose(); }

            // A request; the reply's parameters, or TimeoutException, or HidppError.
            public byte[] Request(byte index, byte feature, int function, byte[] parameters, int timeoutMs = Hidpp.RequestTimeoutMs)
            {
                var message = Hidpp.Request(index, feature, function, parameters);
                var result = Hid.Transact<object>(_all, () => _long.Write(message), report =>
                {
                    var (reply, error) = Hidpp.Match(report, index, feature, function);
                    return reply is not null ? reply : error is { } code ? new HidppError(code) : null;
                }, timeoutMs);
                return result switch { byte[] reply => reply, HidppError error => throw error, _ => throw new TimeoutException() };
            }

            // A HID++ 1.0 register read, sent short.
            public byte[] Register(byte index, byte register)
            {
                // HID++ 1.0 registers are read with short reports, which only the short collection takes.
                if (_all.Count < 2) throw new HidppError(0);
                var shortDevice = _all[1];
                var result = Hid.Transact<object>(_all, () => shortDevice.Write(Hidpp.RegisterRequest(index, register)), report =>
                {
                    if (report.Length < 6 || report[1] != index) return null;
                    if (report[2] == 0x81 && report[3] == register) return report[4..];
                    if (report[2] == 0x8F && report[3] == 0x81 && report[4] == register) return new HidppError(report[5]);
                    return null;
                }, Hidpp.RequestTimeoutMs);
                return result switch { byte[] reply => reply, HidppError error => throw error, _ => throw new TimeoutException() };
            }
        }

        private sealed class Device(Channel channel, byte index, Slot slot)
        {
            public readonly Slot Slot = slot;

            // A feature's function; null when the device lacks the feature.
            public byte[]? Call(int feature, int function, params byte[] parameters)
            {
                if (!Slot.Features.TryGetValue(feature, out var featureIndex))
                    Slot.Features[feature] = featureIndex = channel.Request(index, 0x00, 0, Hidpp.FeatureParameters(feature))[0];
                return featureIndex == 0 ? null : channel.Request(index, featureIndex, function, parameters);
            }

            public string ReadName()
            {
                var count = Call(Hidpp.DeviceName, 0);
                if (count is null) return "";
                var name = new List<byte>();
                while (name.Count < count[0])
                {
                    var chunk = Call(Hidpp.DeviceName, 1, (byte)name.Count);
                    var part = (chunk ?? []).Take(count[0] - name.Count).TakeWhile(b => b != 0).ToArray();
                    if (part.Length == 0) break;
                    name.AddRange(part);
                }
                return System.Text.Encoding.UTF8.GetString([.. name]).Trim();
            }

            public DeviceKind ReadKind() => Call(Hidpp.DeviceName, 2) is { } reply ? Hidpp.Kind(reply[0]) : DeviceKind.Other;

            // The first of 0x1004, 0x1000, 0x1001 and the headsets' 0x1F20 the device has that gives a level (a reply without a valid
            // one moves on to the next; myfinder-device-battery's logitech.py). A headset that is off answers 0x1F20 without its
            // connected bit, and one connected but not active answers it with an error: no reading either way.
            public BatteryRead? ReadBattery()
            {
                if (Call(Hidpp.UnifiedBattery, 1) is { } status && Hidpp.Unified(status) is { } unified) return unified;
                if (Call(Hidpp.BatteryStatus, 0) is { } level && Hidpp.Status(level) is { } read) return read;
                if (Call(Hidpp.BatteryVoltage, 0) is { } voltage && Hidpp.Voltage(voltage) is { } volts) return volts;
                bool g535 = Slot.Hardware == Devices.Hardware(Hidpp.Vendor, Hidpp.G535);
                try { return Call(Hidpp.AdcMeasurement, 0) is { } adc ? Hidpp.Adc(adc, g535) : null; }
                catch (HidppError) when (Slot.Features.GetValueOrDefault(Hidpp.AdcMeasurement) != 0) { return null; }
            }
        }
    }
}
