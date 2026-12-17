using System.Diagnostics;
using System.Windows.Threading;
using BrimDeck.Core;
using BrimDeck.Native;

// Reads this machine's wireless devices the way the devices page does (DeviceBatteries), read only: nothing is paired, written
// or changed. A machine may have none connected, so the checks hold either way: every reading is a percentage or none, every
// device has a name and a key, stopping clears the list, and starting and stopping again leaves no handles behind. What was
// read is printed.
internal static class DeviceChecks
{
    public static void UsbBatteryReports(Action<string, bool> check)
    {
        var mk = new HidInfo { Path = "mk870", Vendor = 0x3151, Product = 0x4015, ProductName = "FL-ESPORTS MK870" };
        using var scan = new HidBatteries(Dispatcher.CurrentDispatcher, (_, _) => { });
        var found = new Dictionary<DeviceSource, List<DeviceBattery>>();
        scan.ListUnread([mk], [], [], found);
        check("MK870 on USB without a battery report stays visible with unknown level",
            found[DeviceSource.Hid] is [{ Kind: DeviceKind.Keyboard, Name: "FL-ESPORTS MK870", Percent: null, Charging: false }]);
        mk.ProductName = "";
        found.Clear();
        scan.ListUnread([mk], [], [], found);
        check("A shared 4015 cable with no product name is listed without guessing a model",
            found[DeviceSource.Hid] is [{ Kind: DeviceKind.Keyboard, Percent: null } unknown] && unknown.Name.Contains("3151:4015"));

        // One HIDP_VALUE_CAPS input usage range containing Generic Device Controls / Battery Strength.
        var cap = new byte[72];
        cap[0] = 6; cap[2] = 7; cap[6] = 1; cap[12] = 1; cap[44] = 100; cap[56] = 0x1F; cap[58] = 0x21;
        Hid.AddBatteryFields(cap, BatteryReportType.Input, mk.BatteryFields);
        check("USB input battery capability keeps its report ID, link and logical range",
            mk.BatteryFields is [{ Type: BatteryReportType.Input, ReportId: 7, Page: 6, Usage: 0x20, Link: 1, Min: 0, Max: 100 }]);
        check("A short input report can contain a true zero, but missing bytes cannot supply a level",
            Hid.ReceivedValue([7, 0, 0], 2, data => data[1]) == 0 && Hid.ReceivedValue([7, 0, 0], 2, data => data[2]) is null
            && Hid.ReceivedValue([7, 0, 0], 1, data => data[1]) is null);
        var standard = HidBatteries.StandardBattery(mk, field => field.Type == BatteryReportType.Input ? 57 : null);
        check("Only a value in the declared range gives a USB percentage",
            standard is { Kind: DeviceKind.Keyboard, Percent: 57 }
            && HidBatteries.StandardBattery(mk, _ => null) is null && HidBatteries.StandardBattery(mk, _ => 255) is null);
        found[DeviceSource.Hid] = [standard!];
        scan.ListUnread([mk], [], [], found);
        check("A valid standard report takes precedence over an unread placeholder",
            found[DeviceSource.Hid] is [{ Percent: 57 }]);
        mk.BatteryFields.Insert(0, mk.BatteryFields[0] with { Type = BatteryReportType.Feature });
        check("An unavailable feature report still allows a valid input reading",
            HidBatteries.StandardBattery(mk, field => field.Type == BatteryReportType.Feature ? throw new TimeoutException() : 43) is { Percent: 43 });
        cap[0] = 0x85; cap[56] = 0x43; cap[58] = 0x46;
        Hid.AddBatteryFields(cap, BatteryReportType.Input, mk.BatteryFields, button: true);
        check("The standard charging flag is read from the declared HID button range",
            mk.BatteryFields.Last() is { Charging: true, Button: true, Usage: 0x44, ReportId: 7, Link: 1 });
        check("Charging alone is visible even when the level query times out",
            HidBatteries.StandardBattery(mk, field => field.Charging ? 1 : field.Type == BatteryReportType.Feature ? throw new TimeoutException() : null)
                is { Percent: null, Charging: true });
        check("The reported level and charging flag are independent",
            HidBatteries.StandardBattery(mk, field => field.Charging ? 1 : 57) is { Percent: 57, Charging: true }
            && HidBatteries.StandardBattery(mk, field => field.Charging ? 0 : 100) is { Percent: 100, Charging: false }
            && HidBatteries.StandardBattery(mk, field => field.Charging ? 0 : null) is null
            && HidBatteries.StandardBattery(mk, field => field.Charging ? 255 : 0) is { Percent: 0, Charging: false });
        var yzw = new HidInfo { Path = "yzw-keyboard", Vendor = 0x05AC, Product = 0x024F, UsagePage = 1, Usage = 6,
            FeatureLength = 65, ProductName = "FL-ESPORTS MK870" };
        var side = new HidInfo { Path = "yzw-vendor", Vendor = 0x05AC, Product = 0x024F, UsagePage = 0xFFFF, Usage = 1,
            InputLength = 4, InputIds = [5] };
        found.Clear();
        scan.ListUnread([side, yzw], [], [], found);
        bool namedOk = found[DeviceSource.Hid] is [{ Name: "FL-ESPORTS MK870", Kind: DeviceKind.Keyboard, Percent: null, Charging: false }]
            && BrandFamilies.Find(HidBatteries.Shape(yzw)) is null && BrandFamilies.Find(HidBatteries.Shape(side)) is null;
        yzw.ProductName = "";
        found.Clear();
        scan.ListUnread([yzw], [], [], found);
        bool unnamedOk = found[DeviceSource.Hid] is [{ Name: var label, Kind: DeviceKind.Keyboard }] && label.Contains("05AC:024F");
        found[DeviceSource.Hid] = [found[DeviceSource.Hid][0] with { Percent = 63, Charging = true }];
        scan.ListUnread([yzw], [], [], found);
        bool realWins = found[DeviceSource.Hid] is [{ Percent: 63, Charging: true }];
        found.Clear();
        yzw.FeatureLength = 0;
        scan.ListUnread([yzw, side], [], [], found);
        check("#397 05AC:024F keyboard: lists once with USB name or ID fallback, yields to real battery, and ignores bare vendor collection",
            namedOk && unnamedOk && realWins && found.Count == 0);

        var cables = new[] { (0x0BDA, 0xFFD4, DeviceKind.Mouse), (0x373B, 0x12D3, DeviceKind.Headphones), (0x0955, 0x7210, DeviceKind.Controller) };
        bool cablesOk = cables.All(c =>
        {
            found.Clear();
            scan.ListUnread([new HidInfo { Path = "usb", Vendor = c.Item1, Product = c.Item2 }], [], [], found);
            return found[DeviceSource.Hid] is [{ Percent: null, Charging: false } device] && device.Kind == c.Item3;
        });
        check("Known USB cables remain listed with their kind when no battery interface answers", cablesOk);
    }

    public static void PushedNames(Action<string, bool> check)
    {
        var receiver = new HidInfo { Path = "vt7-receiver", Vendor = 0x24AE, Product = 0x1413 };
        var cable = new HidInfo { Path = "vt7-cable", Vendor = 0x24AE, Product = 0x4613 };
        var battery = new BatteryRead(44);

        check("devices: pushed Rapoo VT7 receiver/cable name the mouse, and a supplied name takes precedence",
            HidBatteries.Pushed(receiver, Pushes.Kind.Rapoo, battery, name: null) is { Name: "Rapoo VT7", Kind: DeviceKind.Mouse, Lowest: 44 }
            && HidBatteries.Pushed(cable, Pushes.Kind.Rapoo, battery, name: null) is { Name: "Rapoo VT7", Kind: DeviceKind.Mouse, Lowest: 44 }
            && HidBatteries.Pushed(receiver, Pushes.Kind.Rapoo, battery, name: "Reported name").Name == "Reported name");
    }

    public static void Run(Action<string, bool> check)
    {
        PathFilters(check);
        // As HidBatteries.Scan does: a Bluetooth collection no reader speaks to is not opened (a sleeping device could hold its
        // string requests), and none is asked for its battery usages.
        var opened = Hid.Paths().Where(path => !Hid.IsBluetooth(path) || HidBatteries.Spoken(Hid.Ids(path))).ToList();
        var infos = opened.Select(path => Hid.Query(path, batteries: !Hid.IsBluetooth(path))).OfType<HidInfo>().ToList();
        check("devices: HID collections list and open for their attributes", opened.Count == 0 || infos.Count > 0 && infos.All(info => info.Vendor >= 0 && info.InputLength >= 0));

        var batteries = new DeviceBatteries(Dispatcher.CurrentDispatcher);
        Pump(TimeSpan.FromMilliseconds(100));
        int handles = Process.GetCurrentProcess().HandleCount;
        int threads = Threads();
        batteries.SetDemand(DeviceDemand.Watch);
        // Until every source has listed what is connected, or the orchestrator's ten-second cap has passed.
        long settleBy = Environment.TickCount64 + 11_000;
        while (!batteries.Settled && Environment.TickCount64 < settleBy) Pump(TimeSpan.FromMilliseconds(250));
        var read = batteries.All.ToList();
        foreach (var device in read) Console.WriteLine($"  device: {device.Kind} {Devices.Figure(device.Lowest)}{(device.Charging ? " charging" : "")} via {device.Source}: {device.Name}");
        check("devices: the sources settle, and every reading is a percentage or none", batteries.Settled
            && read.All(device => device.Name.Length > 0 && device.Key.Length > 0 && device.Lowest is null or (>= 0 and <= 100)));
        check("devices: one entry per device", read.Select(device => device.Key).Distinct().Count() == read.Count);
        batteries.SetDemand(DeviceDemand.None);
        // Asked for less, the sources linger ten seconds before they stop.
        Pump(TimeSpan.FromSeconds(11));
        check("devices: stopped, nothing is listed", batteries.All.Count == 0 && batteries.Demand == DeviceDemand.None);
        // The first run loads what stays loaded (WinRT, the worker thread); later runs must not add to it.
        var counts = new List<int> { Handles() };
        var threadCounts = new List<int> { Threads() };
        for (int i = 0; i < 4; i++)
        {
            batteries.SetDemand(DeviceDemand.Watch); Pump(TimeSpan.FromSeconds(1.5));
            batteries.SetDemand(DeviceDemand.None); Pump(TimeSpan.FromSeconds(11));
            counts.Add(Handles());
            threadCounts.Add(Threads());
        }
        Console.WriteLine($"  device handles: {handles} before the first start, then {string.Join(", ", counts)} after each stop");
        Console.WriteLine($"  threads: {threads} before the first start, then {string.Join(", ", threadCounts)} after each stop");
        check("devices: starting and stopping again leaves no handles behind", counts[^1] - counts[1] < 12);
        // The HID worker ends when nothing is wanted, so the threads after the last stop are no more than after the first; one
        // more is allowed for the thread pool and WinRT, which start and end threads of their own.
        check("devices: starting and stopping again leaves no threads behind", threadCounts[^1] <= threadCounts[0] + 1);
        // Started again after all those stops, every source watches afresh: the same devices are listed again, with readings.
        int changes = 0;
        batteries.Changed += () => changes++;
        batteries.SetDemand(DeviceDemand.Watch);
        settleBy = Environment.TickCount64 + 11_000;
        while (!batteries.Settled && Environment.TickCount64 < settleBy) Pump(TimeSpan.FromMilliseconds(250));
        var again = batteries.All.ToList();
        check("devices: started again, the same devices are listed and read", batteries.Settled && (read.Count == 0 || changes > 0)
            && read.Select(device => device.Key).Order().SequenceEqual(again.Select(device => device.Key).Order())
            && read.Where(device => device.Lowest is not null).All(device => again.Single(other => other.Key == device.Key).Lowest is not null));
        batteries.SetDemand(DeviceDemand.None); Pump(TimeSpan.FromSeconds(11));
        batteries.Dispose();
    }

    private static int Handles() { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); return Process.GetCurrentProcess().HandleCount; }
    private static int Threads() => Process.GetCurrentProcess().Threads.Count;

    // What the HID source opens, from the path alone: the vendor and product of a USB, classic Bluetooth and LE path, the link,
    // and which vendors' Bluetooth collections are opened at all.
    private static void PathFilters(Action<string, bool> check)
    {
        const string usb = @"\\?\hid#vid_046d&pid_c52b&mi_02&col01#8&2a3b4c5d&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}";
        const string classic = @"\\?\hid#{00001124-0000-1000-8000-00805f9b34fb}_vid&0002054c_pid&0ce6#9&1a2b3c4d&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}";
        const string le = @"\\?\hid#{00001812-0000-1000-8000-00805f9b34fb}_dev_vid&02046d_pid&b023_rev&0007_d1c2b3a4f5e6&col02#a&1b2c3d4e&0&0001#{4d1e55b2-f16f-11cf-88cb-001111000030}";
        check("devices: vendor and product from USB, classic and LE paths", Hid.Ids(usb) == (0x046D, 0xC52B) && Hid.Ids(classic) == (0x054C, 0x0CE6) && Hid.Ids(le) == (0x046D, 0xB023)
            && Hid.Ids(@"\\?\hid#acpi0c50&col01#1#{4d1e55b2}") == (0, 0));
        check("devices: Bluetooth paths, classic and LE, are told from USB", !Hid.IsBluetooth(usb) && Hid.IsBluetooth(classic) && Hid.IsBluetooth(le));
        check("devices: on Bluetooth only the vendors a reader speaks to are opened", HidBatteries.Spoken(Hid.Ids(classic)) && !HidBatteries.Spoken(Hid.Ids(le))
            && HidBatteries.Spoken((0x1532, 0x00C1)) && !HidBatteries.Spoken((0x1532, 0x9999)) && !HidBatteries.Spoken((0x0BDA, 0x4762)) && !HidBatteries.Spoken((0x1915, 0x0001))
            && HidBatteries.Spoken((0x1038, 0x12AD)) && !HidBatteries.Spoken((0x045E, 0x0B13)) && !HidBatteries.Spoken((0, 0)));
        check("devices: an LE path carries the address, a classic one does not", Devices.AddressIn(le) == "D1C2B3A4F5E6" && Devices.AddressIn(classic) is null);
    }

    private static void Pump(TimeSpan time)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = time };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }
}
