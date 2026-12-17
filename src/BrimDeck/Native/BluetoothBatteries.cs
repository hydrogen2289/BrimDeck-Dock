using System.Runtime.InteropServices.WindowsRuntime;
using System.Windows.Threading;
using BrimDeck.Core;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;

namespace BrimDeck.Native;

// Paired Bluetooth devices and the battery Windows itself reads for them, as Settings › Bluetooth shows it: the device node's
// DEVPKEY_Bluetooth_Battery ({104EA319-6EE2-4701-BD47-8DDBF425BBE5}, 2), which Windows keeps for hands-free headsets (the
// AT+IPHONEACCEV/+BIEV level on the HFP node) and for Bluetooth LE devices with a battery service (on the BTHLE node). Two
// watchers follow the paired devices (association endpoints, for the name, the kind and whether each is connected) and the
// Bluetooth device nodes (for the level). Windows does not tell when a node's level changes (BlueGauge's notes), so the
// connected devices' levels are read again from its cache every 5 seconds (DevicePolling.Cached), which reaches no device.
// Windows leaves the last level on a node after the device disconnects, so only connected devices are listed. Every connected
// LE device's own battery service (GattBattery) is followed too: its level where Windows has none, and whether it charges where
// the device tells it (Battery Level Status), which Windows never keeps.
internal sealed class BluetoothBatteries(Dispatcher dispatcher, Action<DeviceSource, IReadOnlyList<DeviceBattery>> report) : IDeviceSource
{
    private const string BatteryKey = "{104EA319-6EE2-4701-BD47-8DDBF425BBE5} 2";
    private const string Connected = "System.Devices.Aep.IsConnected", Address = "System.Devices.Aep.DeviceAddress", Category = "System.Devices.Aep.Category",
        Appearance = "System.Devices.Aep.Bluetooth.Le.Appearance";
    private static readonly string[] EndpointProperties = [Connected, Address, Category, Appearance];

    private sealed record Endpoint(string Id, string Name, string? Address, string? Category, int? Appearance, bool Connected, bool LowEnergy);
    private readonly Dictionary<string, Endpoint> _endpoints = [];
    // Device node id → (address, level).
    private readonly Dictionary<string, (string Address, int? Level)> _nodes = [];
    private readonly Dictionary<string, GattBattery> _gatt = [];
    private readonly List<DeviceWatcher> _watchers = [];
    private readonly List<DispatcherTimer> _followUps = [];
    private DispatcherTimer? _poll;
    private DeviceDemand _demand;
    private bool _nodesListed, _readingAll, _pendingForceAll, _pendingAtOnce;
    private long _disconnectedReadAt;
    private int _generation;

    // Every watcher that started has listed what there is.
    public bool Listed => _listed >= _watchers.Count;
    private int _listed;

    public void Start(DeviceDemand demand)
    {
        bool running = _watchers.Count > 0;
        _demand = demand;
        if (!running)
        {
            int generation = ++_generation;
            Watch(BluetoothDevice.GetDeviceSelectorFromPairingState(true), EndpointProperties, DeviceInformationKind.AssociationEndpoint, generation, lowEnergy: false);
            Watch(BluetoothLEDevice.GetDeviceSelectorFromPairingState(true), EndpointProperties, DeviceInformationKind.AssociationEndpoint, generation, lowEnergy: true);
            Watch("System.Devices.DeviceInstanceId:~<\"BTH\"", [BatteryKey], DeviceInformationKind.Device, generation, lowEnergy: null);
        }
        // The page and the collapsed reading poll the GATT levels.
        if (demand == DeviceDemand.Watch)
        {
            _poll ??= new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = DevicePolling.Cached };
            _poll.Tick -= PollTick; _poll.Tick += PollTick; _poll.Start();
        }
        else _poll?.Stop();
        Publish();
    }

    public void Stop()
    {
        _generation++;
        foreach (var watcher in _watchers)
        {
            try { if (watcher.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted) watcher.Stop(); } catch { }
        }
        _watchers.Clear();
        _poll?.Stop();
        foreach (var timer in _followUps) timer.Stop();
        _followUps.Clear();
        foreach (var gatt in _gatt.Values) gatt.Dispose();
        _gatt.Clear(); _endpoints.Clear(); _nodes.Clear(); _nodesListed = false; _listed = 0; _readingAll = false; _pendingForceAll = _pendingAtOnce = false; _disconnectedReadAt = 0;
        report(DeviceSource.Bluetooth, []); report(DeviceSource.Gatt, []);
    }

    // The page opened: Windows' levels at once, the GATT ones that send no notices as their minute allows.
    public void Refresh() => ReadAll(force: false);
    public void ReadNow(bool woke) => ReadAll(force: true, atOnce: woke);

    // Windows' own levels for the connected devices (a property read from its cache, about half a millisecond each), and the
    // GATT values whose devices send no notices, once a minute or (force) now. Connected endpoints are read every tick, while
    // disconnected endpoints are checked on a slower fallback (30s) or on force/wake since DeviceWatcher.Updated handles normal reconnects.
    private const long DisconnectedFallbackMs = 30_000;
    private static bool ShouldRereadNode(KeyValuePair<string, (string Address, int? Level)> node)
        => node.Value.Level is not null || !node.Key.Contains("BTHLEDevice", StringComparison.OrdinalIgnoreCase);

    // atOnce: the computer woke, so a keyboard or mouse is read too when it has not been used (DeviceUse).
    private void ReadAll(bool force = false, bool atOnce = false)
    {
        if (_demand != DeviceDemand.Watch) return;
        foreach (var gatt in _gatt.Values) gatt.Poll(force, atOnce);
        if (_readingAll)
        {
            if (force) _pendingForceAll = true;
            if (atOnce) _pendingAtOnce = true;
            return;
        }
        int generation = _generation;
        long now = Environment.TickCount64;
        bool includeDisconnected = force || _disconnectedReadAt == 0 || now - _disconnectedReadAt >= DisconnectedFallbackMs;
        if (includeDisconnected) _disconnectedReadAt = now;
        var endpointIds = new List<string>(_endpoints.Count);
        var connected = new HashSet<string>();
        foreach (var (id, endpoint) in _endpoints)
        {
            if (endpoint.Connected)
            {
                endpointIds.Add(id);
                if (endpoint.Address is { } address) connected.Add(address);
            }
            else if (includeDisconnected) endpointIds.Add(id);
        }
        var nodeIds = new List<string>();
        if (connected.Count > 0)
        {
            foreach (var node in _nodes)
                if (connected.Contains(node.Value.Address) && ShouldRereadNode(node)) nodeIds.Add(node.Key);
        }
        if (endpointIds.Count == 0 && nodeIds.Count == 0) return;
        _readingAll = true;
        _ = Task.Run(async () =>
        {
            var endpointProps = new List<(string Id, Dictionary<string, object?> Props)>(endpointIds.Count);
            foreach (var id in endpointIds)
            {
                try { endpointProps.Add((id, Copy((await DeviceInformation.CreateFromIdAsync(id, EndpointProperties, DeviceInformationKind.AssociationEndpoint)).Properties))); }
                catch { }
            }
            var nodeProps = new List<(string Id, Dictionary<string, object?> Props)>(nodeIds.Count);
            foreach (var id in nodeIds)
            {
                try { nodeProps.Add((id, Copy((await DeviceInformation.CreateFromIdAsync(id, [BatteryKey], DeviceInformationKind.Device)).Properties))); }
                catch { }
            }
            _ = dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                _readingAll = false;
                if (generation != _generation) return;
                bool changed = false;
                List<string>? reconnected = null;
                foreach (var (id, props) in endpointProps)
                {
                    if (!_endpoints.ContainsKey(id)) continue;
                    if (Update(id, props, deferPublish: true, out var newlyConnected))
                    {
                        changed = true;
                        if (newlyConnected is not null) (reconnected ??= []).Add(newlyConnected);
                    }
                }
                foreach (var (id, props) in nodeProps)
                {
                    if (_nodes.ContainsKey(id) && Node(id, props, update: true, deferPublish: true)) changed = true;
                }
                if (changed) Publish();
                if (reconnected is not null)
                    foreach (var address in reconnected) { RereadAddressNodes(address, generation); ScheduleNodeFollowUp(address, generation); }
                if (_pendingForceAll) { _pendingForceAll = false; bool atOnce = _pendingAtOnce; _pendingAtOnce = false; ReadAll(force: true, atOnce); }
            });
        });
    }
    private void RereadAddressNodes(string address, int generation)
    {
        var nodeIds = new List<string>();
        foreach (var node in _nodes)
            if (node.Value.Address == address && ShouldRereadNode(node)) nodeIds.Add(node.Key);
        if (nodeIds.Count == 0) return;
        _ = Task.Run(async () =>
        {
            var nodeProps = new List<(string Id, Dictionary<string, object?> Props)>(nodeIds.Count);
            foreach (var id in nodeIds)
            {
                try { nodeProps.Add((id, Copy((await DeviceInformation.CreateFromIdAsync(id, [BatteryKey], DeviceInformationKind.Device)).Properties))); }
                catch { }
            }
            if (nodeProps.Count == 0) return;
            _ = dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                if (generation != _generation) return;
                bool changed = false;
                foreach (var (id, props) in nodeProps)
                    if (_nodes.ContainsKey(id) && Node(id, props, update: true, deferPublish: true)) changed = true;
                if (changed) Publish();
            });
        });
    }
    private void ScheduleNodeFollowUp(string address, int generation)
    {
        var timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = TimeSpan.FromSeconds(2) };
        _followUps.Add(timer);
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            _followUps.Remove(timer);
            if (generation != _generation || _demand != DeviceDemand.Watch) return;
            RereadAddressNodes(address, generation);
            if (_gatt.TryGetValue(address, out var reader)) reader.Poll(force: true, atOnce: true);
        };
        timer.Start();
    }
    private void PollTick(object? sender, EventArgs e) => ReadAll();

    private void Watch(string aqs, string[] properties, DeviceInformationKind kind, int generation, bool? lowEnergy)
    {
        DeviceWatcher watcher;
        try { watcher = DeviceInformation.CreateWatcher(aqs, properties, kind); }
        catch { return; }
        void Post(Action action) => dispatcher.BeginInvoke(DispatcherPriority.Background, () => { if (generation == _generation) action(); });
        bool node = lowEnergy is null;
        watcher.Added += (_, info) => { var id = info.Id; var name = info.Name; var props = Copy(info.Properties); Post(() => { if (node) Node(id, props); else Add(id, name, props, lowEnergy == true); }); };
        watcher.Updated += (_, update) => { var id = update.Id; var props = Copy(update.Properties); Post(() => { if (node) Node(id, props, update: true); else Update(id, props); }); };
        watcher.Removed += (_, update) => { var id = update.Id; Post(() => { if (node) _nodes.Remove(id); else _endpoints.Remove(id); Publish(); }); };
        watcher.EnumerationCompleted += (_, _) => Post(() => { if (node) _nodesListed = true; _listed++; Publish(); });
        try { watcher.Start(); _watchers.Add(watcher); } catch { }
    }
    // Windows sometimes reports the same property twice (e.g. System.Devices.InterfaceEnabled), and ToDictionary
    // throws on a duplicate key; indexer assignment keeps the last value instead, so callers never crash on it.
    private static Dictionary<string, object?> Copy(IReadOnlyDictionary<string, object> properties)
    {
        var copy = new Dictionary<string, object?>(properties.Count);
        foreach (var pair in properties) copy[pair.Key] = pair.Value;
        return copy;
    }

    private static string? EndpointAddress(string id, Dictionary<string, object?> properties)
        => Devices.AddressIn(Text(properties, Address)) ?? Devices.AddressIn(id);

    private void Add(string id, string name, Dictionary<string, object?> properties, bool lowEnergy)
    {
        _endpoints[id] = new Endpoint(id, name, EndpointAddress(id, properties), Text(properties, Category), properties.TryGetValue(Appearance, out var a) && a is ushort raw ? raw : null,
            properties.TryGetValue(Connected, out var c) && c is true, lowEnergy);
        Publish();
    }
    private bool Update(string id, Dictionary<string, object?> properties, bool deferPublish = false)
        => Update(id, properties, deferPublish, out _);

    private bool Update(string id, Dictionary<string, object?> properties, bool deferPublish, out string? newlyConnected)
    {
        newlyConnected = null;
        if (!_endpoints.TryGetValue(id, out var known)) return false;
        bool wasConnected = known.Connected;
        var updated = known;
        if (properties.TryGetValue(Connected, out var c)) updated = updated with { Connected = c is true };
        if (properties.TryGetValue(Address, out _)) updated = updated with { Address = EndpointAddress(id, properties) ?? updated.Address };
        if (properties.TryGetValue(Category, out _)) updated = updated with { Category = Text(properties, Category) };
        if (properties.TryGetValue(Appearance, out var a) && a is ushort raw) updated = updated with { Appearance = raw };
        if (updated == known) return false;
        _endpoints[id] = updated;
        if (!wasConnected && updated.Connected && updated.Address is { } reconnected) newlyConnected = reconnected;
        if (!deferPublish)
        {
            Publish();
            if (newlyConnected is not null)
            {
                RereadAddressNodes(newlyConnected, _generation);
                ScheduleNodeFollowUp(newlyConnected, _generation);
            }
        }
        return true;
    }
    private bool Node(string id, Dictionary<string, object?> properties, bool update = false, bool deferPublish = false)
    {
        if (Devices.AddressIn(id) is not { } address) return false;
        bool has = properties.TryGetValue(BatteryKey, out var value);
        int? level = has && value is byte b ? b : has && value is int i ? i : null;
        // An update that does not carry the level keeps the one known.
        if (update && !has && _nodes.TryGetValue(id, out var known)) level = known.Level;
        if (level is null && !_nodes.ContainsKey(id) && !update) { _nodes[id] = (address, null); return false; }
        if (_nodes.TryGetValue(id, out var was) && was == (address, level)) return false;
        _nodes[id] = (address, level);
        if (!deferPublish) Publish();
        return true;
    }
    private static string? Text(Dictionary<string, object?> properties, string key) => properties.TryGetValue(key, out var value) ? value switch
    {
        string text => text,
        string[] list => string.Join(",", list),
        _ => null
    } : null;

    private void Publish()
    {
        var plain = new List<DeviceBattery>();
        var gatt = new List<DeviceBattery>();
        var wanted = new HashSet<string>();
        foreach (var endpoint in _endpoints.Values)
        {
            if (!endpoint.Connected) continue;
            string? address = endpoint.Address;
            if (address is null) continue;
            int? level = _nodes.Values.Where(node => node.Address == address && node.Level is not null).Select(node => node.Level).FirstOrDefault();
            string? hardware = _nodes.Where(node => node.Value.Address == address).Select(node => Devices.HardwareIn(node.Key)).FirstOrDefault(found => found is not null);
            var kind = Devices.Kind(endpoint.Category, endpoint.Appearance, endpoint.Name);
            // A connected LE device is followed through its own battery service once the nodes are listed: its level where Windows
            // has none, and whether it charges where it tells.
            bool charging = false;
            if (endpoint.LowEnergy && _nodesListed && _demand == DeviceDemand.Watch)
            {
                wanted.Add(address);
                if (!_gatt.TryGetValue(address, out var reader) || reader.EndpointId != endpoint.Id)
                {
                    reader?.Dispose();
                    reader = new GattBattery(endpoint.Id, ulong.Parse(address, System.Globalization.NumberStyles.HexNumber), dispatcher, () => Publish());
                    _gatt[address] = reader; reader.Open();
                }
                reader.Kind = kind;
                charging = reader.Charging == true;
                if (level is null)
                {
                    if (reader.Level is { } read)
                    {
                        gatt.Add(new DeviceBattery("bt:" + address, endpoint.Name, kind, DeviceSource.Gatt, Devices.Clamp(read)) { Address = address, Hardware = hardware, Charging = charging });
                        continue;
                    }
                    if (!reader.Done) continue;
                }
            }
            // A peripheral that reports nothing shows as not available. Anything else (a phone, a computer, a display, a network
            // device) is listed only with a level: without one it is a line that says nothing. The settings can switch each off.
            if (level is null && kind is DeviceKind.Other or DeviceKind.Phone) continue;
            plain.Add(new DeviceBattery("bt:" + address, endpoint.Name, kind, DeviceSource.Bluetooth, level is { } l ? Devices.Clamp(l) : null)
            { Address = address, Hardware = hardware, Charging = charging });
        }
        foreach (var gone in _gatt.Keys.Where(address => !wanted.Contains(address)).ToList()) { _gatt[gone].Dispose(); _gatt.Remove(gone); }
        report(DeviceSource.Bluetooth, plain);
        report(DeviceSource.Gatt, gatt);
    }

    public void Dispose() => Stop();

    // One LE device's battery service: its level (0x2A19) and, where the device has it, its Battery Level Status (Battery Service
    // 1.1, whose power state says whether it charges), each read once and then followed through its notices, as BlueZ, Android
    // and BlueGauge follow the level. Asking for the notices is the one thing written (the characteristics' client configuration,
    // which every Bluetooth host writes; BleBatterySubscribe writes the same so that Windows' own reading stays current). A value
    // whose device cannot send notices is read again once a minute at most (DevicePolling.Gatt): each read reaches the device.
    // Done once the first read has finished, with or without a level.
    private sealed class GattBattery(string endpointId, ulong address, Dispatcher dispatcher, Action changed) : IDisposable
    {
        private static readonly int[] RetryDelaysMs = [1500, 4000, 10000];
        private BluetoothLEDevice? _device;
        private GattDeviceService? _service;
        private GattCharacteristic? _level, _status;
        private bool _levelNotifies, _statusNotifies, _busy, _disposed, _sawDisconnect, _reopen;
        private long _readAt;
        private int _retries;
        private DispatcherTimer? _retry;
        public string EndpointId => endpointId;
        public int? Level { get; private set; }
        public bool? Charging { get; private set; }
        public bool Done { get; private set; }
        // The device's kind, for DeviceUse: a device unused since its last read is not read on the timer.
        public DeviceKind Kind { get; set; } = DeviceKind.Other;
        private string Physical => DeviceUse.Bluetooth(address.ToString("X12"));

        public async void Open()
        {
            if (_busy || _disposed) return;
            _busy = true;
            _readAt = Environment.TickCount64;
            try
            {
                _device = await BluetoothLEDevice.FromIdAsync(endpointId) ?? await BluetoothLEDevice.FromBluetoothAddressAsync(address);
                if (_device is not null && !_disposed)
                {
                    _device.ConnectionStatusChanged += ConnectionChanged;
                    var services = await _device.GetGattServicesForUuidAsync(GattServiceUuids.Battery, BluetoothCacheMode.Cached);
                    if ((services.Status != GattCommunicationStatus.Success || services.Services.Count == 0)
                        && !_disposed && _device.ConnectionStatus == BluetoothConnectionStatus.Connected)
                    {
                        foreach (var old in services.Services) old.Dispose();
                        services = await _device.GetGattServicesForUuidAsync(GattServiceUuids.Battery, BluetoothCacheMode.Uncached);
                    }
                    if (services.Status == GattCommunicationStatus.Success && services.Services.Count > 0)
                    {
                        _service = services.Services[0];
                        foreach (var other in services.Services.Skip(1)) other.Dispose();
                        var characteristics = await _service.GetCharacteristicsAsync(BluetoothCacheMode.Cached);
                        if (characteristics.Status != GattCommunicationStatus.Success
                            && !_disposed && _device.ConnectionStatus == BluetoothConnectionStatus.Connected)
                        {
                            characteristics = await _service.GetCharacteristicsAsync(BluetoothCacheMode.Uncached);
                        }
                        if (characteristics.Status == GattCommunicationStatus.Success)
                        {
                            _level = characteristics.Characteristics.FirstOrDefault(c => c.Uuid == GattCharacteristicUuids.BatteryLevel);
                            _status = characteristics.Characteristics.FirstOrDefault(c => c.Uuid == BatteryService.LevelStatus);
                        }
                    }
                    else
                    {
                        foreach (var old in services.Services) old.Dispose();
                    }
                }
                if (_level is not null && !_disposed) _levelNotifies = await Follow(_level);
                if (_status is not null && !_disposed) _statusNotifies = await Follow(_status);
                await Read(all: true);
            }
            catch { }
            await dispatcher.InvokeAsync(() =>
            {
                _busy = false;
                if (_disposed) { Close(); return; }
                if (_reopen) { _reopen = false; Close(); Done = false; _retries = 0; Open(); return; }
                Done = true;
                if (Level is null) ScheduleRetry();
                changed();
            });
        }

        private void ConnectionChanged(BluetoothLEDevice sender, object args)
        {
            var status = sender.ConnectionStatus;
            dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                if (_disposed || !ReferenceEquals(sender, _device)) return;
                if (status == BluetoothConnectionStatus.Disconnected) { _sawDisconnect = true; return; }
                bool reopen = _sawDisconnect;
                _sawDisconnect = false;
                if (!reopen && Level is not null) return;
                if (_busy) { if (reopen) _reopen = true; return; }
                if (reopen || _level is null) { Close(); Done = false; _retries = 0; Open(); }
                else PollAsync(force: false, retry: true);
            });
        }

        private void ScheduleRetry()
        {
            if (_disposed || Level is not null || _retries >= RetryDelaysMs.Length || _retry?.IsEnabled == true) return;
            _retry ??= new DispatcherTimer(DispatcherPriority.Background, dispatcher);
            _retry.Tick -= RetryTick; _retry.Tick += RetryTick;
            _retry.Interval = TimeSpan.FromMilliseconds(RetryDelaysMs[_retries++]);
            _retry.Start();
        }
        private void RetryTick(object? sender, EventArgs e)
        {
            _retry?.Stop();
            if (_disposed || Level is not null) return;
            PollAsync(force: false, retry: true);
        }

        // Notices asked for, where the characteristic sends them; true when the device took the request.
        private async Task<bool> Follow(GattCharacteristic characteristic)
        {
            var properties = characteristic.CharacteristicProperties;
            var mode = properties.HasFlag(GattCharacteristicProperties.Notify) ? GattClientCharacteristicConfigurationDescriptorValue.Notify
                : properties.HasFlag(GattCharacteristicProperties.Indicate) ? GattClientCharacteristicConfigurationDescriptorValue.Indicate
                : GattClientCharacteristicConfigurationDescriptorValue.None;
            if (mode == GattClientCharacteristicConfigurationDescriptorValue.None) return false;
            characteristic.ValueChanged += ValueChanged;
            try { return await characteristic.WriteClientCharacteristicConfigurationDescriptorAsync(mode) == GattCommunicationStatus.Success; }
            catch { return false; }
        }

        private void ValueChanged(GattCharacteristic sender, GattValueChangedEventArgs args)
        {
            var value = args.CharacteristicValue.ToArray();
            bool level = sender.Uuid == GattCharacteristicUuids.BatteryLevel;
            dispatcher.BeginInvoke(DispatcherPriority.Background, () => Take(level, value));
        }

        // The values whose devices send no notices, once a minute or (force) now; a keyboard or mouse only when it has been used
        // since its last read, or (atOnce) whatever its use.
        public void Poll(bool force, bool atOnce = false) => PollAsync(force, retry: false, atOnce);
        private async void PollAsync(bool force, bool retry, bool atOnce = false)
        {
            if (!Done || _busy || _disposed) return;
            if (_level is null)
            {
                // Opened again only for a device used since (DeviceUse), unless the computer woke.
                if (!retry && !atOnce && force && DeviceUses.Of(Kind) is not null && !DeviceUse.Due(Physical, InputFrom.Any, "gatt")) return;
                if (retry || force && Environment.TickCount64 - _readAt >= 5000)
                {
                    Close();
                    Done = false;
                    Open();
                }
                return;
            }
            bool needLevel = !_levelNotifies || Level is null;
            bool needStatus = _status is not null && !_statusNotifies;
            if (!(needLevel || needStatus)) return;
            if (!force && !retry && !DevicePolling.Gatt.Due(_readAt)) return;
            if (DeviceUses.Of(Kind) is not null)
            {
                if (atOnce || retry) DeviceUse.Asked(Physical, InputFrom.Any, "gatt");
                else if (!DeviceUse.Due(Physical, InputFrom.Any, "gatt")) return;
            }
            _busy = true;
            try { await Read(all: false); } catch { }
            _busy = false;
            if (_disposed) Close();
            else if (_reopen) { _reopen = false; Close(); Done = false; _retries = 0; Open(); }
            else if (Level is null) ScheduleRetry();
        }

        private async Task Read(bool all)
        {
            _readAt = Environment.TickCount64;
            foreach (var (characteristic, need, level) in new[] { (_level, all || !_levelNotifies || Level is null, true), (_status, all || !_statusNotifies, false) })
            {
                if (characteristic is null || !need || _disposed) continue;
                var result = await characteristic.ReadValueAsync(BluetoothCacheMode.Uncached);
                if (result.Status == GattCommunicationStatus.Success && result.Value is { } value)
                {
                    var bytes = value.ToArray();
                    await dispatcher.InvokeAsync(() => Take(level, bytes));
                }
            }
        }

        private void Take(bool level, byte[] value)
        {
            if (_disposed) return;
            int? newLevel = Level;
            bool? newCharging = Charging;
            if (level) { if (value.Length > 0) newLevel = value[0]; }
            else newCharging = BatteryService.Charging(value);
            if (newLevel is not null) _retry?.Stop();
            if (newLevel == Level && newCharging == Charging) return;
            Level = newLevel; Charging = newCharging;
            if (Done) changed();
        }

        public void Dispose()
        {
            _disposed = true;
            _retry?.Stop();
            if (!_busy) Close();
        }

        private void Close()
        {
            _retry?.Stop();
            try
            {
                if (_device is not null) _device.ConnectionStatusChanged -= ConnectionChanged;
                if (_level is not null) _level.ValueChanged -= ValueChanged;
                if (_status is not null) _status.ValueChanged -= ValueChanged;
                _service?.Dispose(); _device?.Dispose();
            }
            catch { }
            _level = _status = null; _service = null; _device = null;
            _levelNotifies = _statusNotifies = _sawDisconnect = false;
        }
    }
}

