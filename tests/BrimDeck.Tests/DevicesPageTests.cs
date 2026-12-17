using System.Text.Json;
using BrimDeck.Core;

// The devices page: layout form selection, settings/migration compatibility, device list ordering/adoption guards,
// and compact-strip retirement.
static class DevicesPageTests
{
    public static void Run(Action<string, bool> check)
    {
        Layout(check);
        Settings(check);
        Adoption(check);
        Strip(check);
    }

    private static void Layout(Action<string, bool> check)
    {
        static DevicesLayout At(double width, double height, int devices) => DevicesLayout.For(width, height, devices, null);
        var (x, y, w, h) = At(420, 152, 4).Place(3, 4, 420, 152);
        check("Devices layout: chooses Single/Tiles/List by count, keeps tiles in bounds, and falls back on non-finite size",
            At(420, 152, 1).Form == DevicesForm.Single && At(420, 152, 4).Form == DevicesForm.Tiles && At(420, 152, 9).Form == DevicesForm.List
            && x >= 0 && y >= 0 && x + w <= 420.5 && y + h <= 152.5
            && At(double.NaN, double.PositiveInfinity, 3).Form == DevicesForm.List);
    }

    private static void Settings(Action<string, bool> check)
    {
        var defaults = new DeckSettings();
        check("Devices settings: defaults and persisted enum ids (DeckPage.Devices == 4, DefaultDeckPage.Devices == 5)",
            defaults.DevicesPage && defaults.DeviceLowPercent == 15 && defaults.DeviceWarningPercent == 25 && defaults.DeviceChoices.Count == 0
            && defaults.DeviceFigures && !defaults.DeviceBatteryEstimates && !defaults.NotchDevices && !defaults.CapsuleDevices
            && defaults.NotchOrder.Contains(CompactPart.Devices)
            && (int)DeckPage.Devices == 4 && (int)DefaultDeckPage.Devices == 5 && DeckPages.Opening(DefaultDeckPage.Devices) == DeckPage.Devices);

        var saved = new DeckSettings
        {
            DevicesWidth = 9999, DevicesHeight = double.NaN, DeviceLowPercent = 7, DeviceWarningPercent = 33,
            DeviceChoices = [new() { Key = "bt:AA", Name = "Mouse", Label = "  ", Color = "#12345G" }, new() { Key = "bt:AA" }, new() { Key = " " },
                new() { Key = "bt:BB", Label = new string('x', 80), Kind = (DeviceKind)40, ChargeColor = "#00ff00" }]
        };
        saved.Normalize();
        var crossed = new DeckSettings { DeviceLowPercent = 30, DeviceWarningPercent = 20 };
        crossed.Normalize();
        var copy = saved.Copy(); copy.DeviceChoices[0].Collapsed = false;
        check("Devices settings: normalization clamps dimensions/thresholds/choices, warning stays above low, and Copy isolates choices",
            saved.DevicesWidth == 1200 && saved.DevicesHeight == 200 && saved.DeviceLowPercent == Devices.DefaultLowPercent
            && saved.DeviceWarningPercent == Devices.DefaultWarningPercent && saved.DeviceChoices.Count == 2
            && saved.DeviceChoices[0] is { Label: null, Color: null }
            && saved.DeviceChoices[1].Label!.Length == DeviceLists.MaximumLabel && saved.DeviceChoices[1].Kind == DeviceKind.Other && saved.DeviceChoices[1].ChargeColor == "#00FF00"
            && crossed.DeviceWarningPercent == 35 && saved.DeviceChoices[0].Collapsed);

        var back = JsonSerializer.Deserialize<DeckSettings>(JsonSerializer.Serialize(new DeckSettings
        {
            DeviceChoices = [new() { Key = "bt:AA", Name = "Mouse", Kind = DeviceKind.Mouse, Label = "Left", Expanded = false, WarningColor = "#FFAA00" }],
            DeviceFigures = false, CapsuleDevices = true, LastPage = DeckPage.Devices, DefaultPage = DefaultDeckPage.Devices
        }))!;
        var sized = new DeckSettings();
        DeckPages.SetSize(sized, DeckPage.Devices, 600, 250);
        check("Devices settings: JSON round-trip and independent page sizing",
            back.DeviceChoices[0] is { Key: "bt:AA", Name: "Mouse", Kind: DeviceKind.Mouse, Label: "Left", Collapsed: true, Expanded: false, WarningColor: "#FFAA00" }
            && !back.DeviceFigures && back.CapsuleDevices && back.ShowsDevices(CompactStyle.Capsule) && !back.ShowsDevices(CompactStyle.Notch)
            && back.LastPage == DeckPage.Devices && back.DefaultPage == DefaultDeckPage.Devices
            && DeckPages.Size(sized, DeckPage.Devices) == (600, 250) && sized.Width == new DeckSettings().Width);

        // Migration compatibility (1.2.2 and 1.2.4 -> 1.3.0): must remain intact.
        var older = SettingsMigrations.Read("""{"AppVersion":"1.2.2","MonitorPage":true,"PanelScale":150,"PageOrder":[2,0,1]}""");
        check("Devices migration: pre-devices 1.2.2 settings get defaults and insert Devices in page order",
            older.DevicesPage && older.DevicesWidth == 460 && older.DevicesHeight == 200 && older.DeviceChoices.Count == 0 && older.DeviceLowPercent == Devices.DefaultLowPercent
            && older.PageOrder.SequenceEqual([DeckPage.Monitor, DeckPage.Usage, DeckPage.Music, DeckPage.Clipboard, DeckPage.Devices, DeckPage.Weather, DeckPage.Notices, DeckPage.Agenda])
            && older.PanelScale == 150);

        var hidden = SettingsMigrations.Read("""
            {"AppVersion":"1.2.4","HiddenDevices":[{"Key":"bt:AA","Name":"Mouse"}],"DeviceLowPercent":20,"NotchMonitor":false,"CapsuleMonitor":true,
             "CompactReadings":[{"Item":2,"Visible":true},{"Item":256,"Visible":true}],"CapsuleOrder":[2,0,1]}
            """, new Version(1, 3, 0), out _);
        var unshown = SettingsMigrations.Read("""{"AppVersion":"1.2.4","CapsuleMonitor":true,"CompactReadings":[{"Item":256,"Visible":false}]}""", new Version(1, 3, 0), out _);
        check("Devices migration: 1.2.4 -> 1.3.0 preserves hidden devices, promotes visible Battery reading to Devices part, and leaves hidden Battery off",
            hidden.DeviceChoices.Single() is { Key: "bt:AA", Name: "Mouse", Collapsed: false, Expanded: false, Label: null }
            && hidden.CapsuleDevices && !hidden.NotchDevices && hidden.CompactReadings.All(r => r.Item != CompactMonitorItems.Battery)
            && hidden.CapsuleOrder.TakeLast(4).SequenceEqual([CompactPart.Devices, CompactPart.Notices, CompactPart.Agenda, CompactPart.Weather])
            && hidden.DeviceWarningPercent == 30 && !unshown.CapsuleDevices && !unshown.NotchDevices);

        static DeviceBattery Device(string key, string name, int? percent, DeviceKind kind = DeviceKind.Mouse) => new(key, name, kind, DeviceSource.Bluetooth, percent);
        IReadOnlyList<DeviceBattery> all = [Device("a", "A", 80), Device("b", "B", 20), Device("c", "C", null, DeviceKind.Pen), Device("d", "D", 50)];
        List<DeviceChoice> choices = [new() { Key = "c" }, new() { Key = "b", Label = "Mine", Collapsed = false }, new() { Key = "gone", Name = "Gone", Expanded = false }];
        var remembered = DeviceLists.Remember(all, choices, ["d", "a"]);
        check("Device lists: Ordered/Expanded/Collapsed apply user order, labels and switches; Remember retains offline entries",
            DeviceLists.Ordered(all, choices).Select(d => d.Name).SequenceEqual(["C", "Mine", "A", "D"])
            && DeviceLists.Expanded(all, [new() { Key = "a", Expanded = false }]).Select(d => d.Key).SequenceEqual(["b", "c", "d"])
            && DeviceLists.Collapsed(all, choices).Select(d => d.Key).SequenceEqual(["c", "a", "d"])
            && remembered.Select(c => c.Key).SequenceEqual(["d", "a", "c", "b", "gone"])
            && remembered[3] is { Name: "B", Label: "Mine", Collapsed: false } && remembered[4] is { Name: "Gone", Expanded: false }
            && remembered[2].Kind == DeviceKind.Pen && !ReferenceEquals(remembered[3], choices[1]));
    }

    private static void Adoption(Action<string, bool> check)
    {
        IReadOnlyList<DeviceBattery> btNew =
        [
            new("bt:OTHER", "Keyboard", DeviceKind.Keyboard, DeviceSource.Bluetooth, 90),
            new("bt:AA12", "HUAWEI Mouse WYN", DeviceKind.Mouse, DeviceSource.Gatt, 80) { Address = "AA12" }
        ];
        List<DeviceChoice> btChoices =
        [
            new() { Key = "bt:AA11", Name = "HUAWEI Mouse WYN", Kind = DeviceKind.Mouse, Label = "Work Mouse",
                Collapsed = false, Expanded = false, Color = "#112233", ChargeColor = "#00FF00", WarningColor = "#FFAA00", CriticalColor = "#FF0000" },
            new() { Key = "bt:OTHER", Name = "Keyboard", Kind = DeviceKind.Keyboard }
        ];
        List<DeviceChoice> btShownChoices = [new() { Key = "bt:AA11", Name = "HUAWEI Mouse WYN", Kind = DeviceKind.Mouse, Label = "Desk", Collapsed = true, Expanded = true, Color = "#224466" }];
        var btAdopted = DeviceLists.Adopt(btNew, btChoices);
        check("Device adoption: Bluetooth re-addressing preserves label, colors, switches (both Collapsed false and true) and position",
            btAdopted is { Count: 2 }
            && btAdopted[0] is { Key: "bt:AA12", Name: "HUAWEI Mouse WYN", Kind: DeviceKind.Mouse, Label: "Work Mouse", Collapsed: false, Expanded: false, Color: "#112233", ChargeColor: "#00FF00", WarningColor: "#FFAA00", CriticalColor: "#FF0000" }
            && DeviceLists.Ordered(btNew, btChoices).Select(d => d.Name).SequenceEqual(["Work Mouse", "Keyboard"])
            && DeviceLists.Collapsed(btNew, btChoices).Select(d => d.Key).SequenceEqual(["bt:OTHER"])
            && DeviceLists.Expanded(btNew, btChoices).Select(d => d.Key).SequenceEqual(["bt:OTHER"])
            && DeviceLists.Remember(btNew, btChoices).Select(c => c.Key).SequenceEqual(["bt:AA12", "bt:OTHER"])
            && DeviceLists.Collapsed(btNew, btShownChoices).Single(d => d.Key == "bt:AA12").Name == "Desk"
            && DeviceLists.Adopt(btNew, btShownChoices)?[0] is { Key: "bt:AA12", Collapsed: true, Color: "#224466" });

        IReadOnlyList<DeviceBattery> dongle = [new("razer:1532:00C1", "Razer Viper V3 Pro", DeviceKind.Mouse, DeviceSource.Razer, 75) { Hardware = "1532:00C1" }];
        IReadOnlyList<DeviceBattery> cable = [new("razer:1532:00C0", "Razer Viper V3 Pro", DeviceKind.Mouse, DeviceSource.Razer, 78) { Hardware = "1532:00C0", Charging = true }];
        IReadOnlyList<DeviceBattery> bluetooth = [new("bt:CCDD", "Razer Viper V3 Pro", DeviceKind.Mouse, DeviceSource.Bluetooth, 76) { Address = "CCDD" }];
        List<DeviceChoice> triChoices = [new() { Key = "razer:1532:00C1", Name = "Razer Viper V3 Pro", Kind = DeviceKind.Mouse, Hardware = "1532:00C1", Label = "Viper", Color = "#00FF88", Collapsed = false }];
        var onCable = DeviceLists.Adopt(cable, triChoices);
        var onBt = DeviceLists.Adopt(bluetooth, onCable ?? []);
        var backOnDongle = DeviceLists.Adopt(dongle, onBt ?? []);
        IReadOnlyList<DeviceBattery> mchose = [new("mchose:3837:1015", "MCHOSE G75 Pro", DeviceKind.Keyboard, DeviceSource.Hid, 64) { Hardware = "3837:1015" }];
        List<DeviceChoice> unreadChoices = [new() { Key = "hid:3837:1015", Name = "3837:1015", Kind = DeviceKind.Other, Hardware = "3837:1015", Label = "G75", Color = "#AABBCC", Collapsed = false }];
        check("Device adoption: tri-mode dongle/cable/BT switching and unread USB upgrade preserve user choices",
            onCable?.Single() is { Key: "razer:1532:00C0", Hardware: "1532:00C0", Label: "Viper", Color: "#00FF88", Collapsed: false }
            && onBt?.Single() is { Key: "bt:CCDD", Hardware: null, Read: true, Label: "Viper", Color: "#00FF88", Collapsed: false }
            && backOnDongle?.Single() is { Key: "razer:1532:00C1", Hardware: "1532:00C1", Label: "Viper", Color: "#00FF88", Collapsed: false }
            && DeviceLists.Adopt(mchose, unreadChoices)?.Single() is { Key: "mchose:3837:1015", Name: "MCHOSE G75 Pro", Kind: DeviceKind.Keyboard, Hardware: "3837:1015", Label: "G75", Color: "#AABBCC", Collapsed: false });

        // Non-adoption safety guards: never guess ambiguous identical models, never steal active/offline sibling, never erase USB Read = false via BT.
        IReadOnlyList<DeviceBattery> twoPads =
        [
            new("ps:1", "DualSense", DeviceKind.Controller, DeviceSource.Sony, 40) { Hardware = "054C:0CE6" },
            new("ps:2", "DualSense", DeviceKind.Controller, DeviceSource.Sony, 90) { Hardware = "054C:0CE6" }
        ];
        List<DeviceChoice> oneOfflinePad = [new() { Key = "ps:old", Name = "DualSense", Kind = DeviceKind.Controller, Hardware = "054C:0CE6", Label = "P1" }];
        IReadOnlyList<DeviceBattery> onePad = [new("ps:3", "DualSense", DeviceKind.Controller, DeviceSource.Sony, 55) { Hardware = "054C:0CE6" }];
        List<DeviceChoice> twoOfflinePads =
        [
            new() { Key = "ps:old1", Name = "DualSense", Kind = DeviceKind.Controller, Hardware = "054C:0CE6", Label = "P1" },
            new() { Key = "ps:old2", Name = "DualSense", Kind = DeviceKind.Controller, Hardware = "054C:0CE6", Label = "P2" }
        ];
        List<DeviceChoice> activePlusOffline =
        [
            new() { Key = "ps:1", Name = "DualSense", Kind = DeviceKind.Controller, Hardware = "054C:0CE6", Label = "Mine" },
            new() { Key = "ps:old", Name = "DualSense", Kind = DeviceKind.Controller, Hardware = "054C:0CE6", Label = "Spare" }
        ];
        IReadOnlyList<DeviceBattery> btSameName = [new("bt:1122", "MCHOSE G75 Pro", DeviceKind.Keyboard, DeviceSource.Bluetooth, 70) { Address = "1122" }];
        IReadOnlyList<DeviceBattery> usbSameHw = [new("mchose:3837:1015", "MCHOSE G75 Pro", DeviceKind.Keyboard, DeviceSource.Hid, null) { Hardware = "3837:1015" }];
        List<DeviceChoice> readOffChoice = [new() { Key = "hid:3837:1015", Name = "MCHOSE G75 Pro", Kind = DeviceKind.Keyboard, Hardware = "3837:1015", Read = false, Label = "KB" }];
        check("Device adoption guards: ambiguous models and sibling pads are never guessed, and USB Read = false is kept on USB and never erased by Bluetooth",
            DeviceLists.Adopt(twoPads, oneOfflinePad) is null && DeviceLists.Adopt(onePad, twoOfflinePads) is null
            && DeviceLists.Adopt(twoPads, activePlusOffline) is null
            && DeviceLists.Adopt(btSameName, readOffChoice) is null
            && DeviceLists.Adopt(usbSameHw, readOffChoice)?.Single() is { Key: "mchose:3837:1015", Hardware: "3837:1015", Read: false, Label: "KB" });
    }

    private static void Strip(Action<string, bool> check)
    {
        var older = CompactMonitor.Normalize([new CompactReading { Item = CompactMonitorItems.Cpu }, new CompactReading { Item = CompactMonitorItems.Battery }]);
        check("Devices strip: retired Battery reading is dropped and Devices part joins default order",
            older.All(r => r.Item != CompactMonitorItems.Battery) && !CompactMonitor.Order.Contains(CompactMonitorItems.Battery) && (CompactMonitor.Every & CompactMonitorItems.Battery) == 0
            && CompactParts.Normalize([CompactPart.Clock, CompactPart.Rings]).TakeLast(4).SequenceEqual([CompactPart.Devices, CompactPart.Notices, CompactPart.Agenda, CompactPart.Weather]));
    }
}
