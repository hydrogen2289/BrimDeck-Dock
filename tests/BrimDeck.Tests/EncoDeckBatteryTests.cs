using BrimDeck.Core;

// EncoDeck's answer on its pipe, as its battery bridge writes it, and how the reading joins the Bluetooth entry of the device.
static class EncoDeckBatteryTests
{
    private static string Answer(string device, string battery)
        => "{\"schema\":1,\"revision\":7,\"generatedAt\":\"2026-11-19T12:00:00Z\",\"device\":" + device + ",\"battery\":{" + battery + "}}\n";
    private static string Device(string name, string? address = "AABBCCDDEEFF", string kind = "Earbuds", string connection = "ControlReady")
        => "{\"name\":\"" + name + "\",\"address\":" + (address is null ? "null" : "\"" + address + "\"") + ",\"kind\":\"" + kind + "\",\"connection\":\"" + connection + "\"}";
    private static string Part(string name, int level, bool charging = false)
        => "\"" + name + "\":{\"level\":" + level + ",\"charging\":" + (charging ? "true" : "false") + ",\"source\":\"DeviceNotification\",\"timestamp\":\"2026-11-19T11:00:00Z\"}";

    public static void Run(Action<string, bool> check)
    {
        var buds = EncoDeckBattery.Parse(Answer(Device("OPPO Enco X4"), Part("left", 80) + "," + Part("right", 70) + "," + Part("case", 40, charging: true)));
        check("EncoDeck: earbuds use lower bud, keep case part, and handle both-charging, single-bud and case-only payloads",
            buds is { Source: DeviceSource.EncoDeck, Kind: DeviceKind.Earbuds, Parts.Count: 3, Percent: 70, Charging: false }
            && buds.Parts[0] == new PartBattery(BatteryPart.Left, 80, false) && buds.Parts[2] == new PartBattery(BatteryPart.Case, 40, true)
            && EncoDeckBattery.Parse(Answer(Device("OPPO Enco X4"), Part("left", 50, true) + "," + Part("right", 60, true))) is { Charging: true, Percent: 50 }
            && EncoDeckBattery.Parse(Answer(Device("OPPO Enco X4"), Part("right", 65))) is { Percent: 65, Parts: [{ Part: BatteryPart.Right }] }
            && EncoDeckBattery.Parse(Answer(Device("OPPO Enco X4"), Part("case", 30))) is { Percent: 30, Parts.Count: 1 });

        check("EncoDeck: headphones, USB receiver, colon address normalization and all-zero address fallback",
            EncoDeckBattery.Parse(Answer(Device("WH-1000XM5", kind: "Headphones"), Part("left", 83, true))) is { Kind: DeviceKind.Headphones, Percent: 83, Charging: true, Parts.Count: 0 }
            && EncoDeckBattery.Parse(Answer(Device("Headset", address: null, kind: "Headphones", connection: "UsbReceiverConnected"), Part("left", 55))) is { Key: "encodeck:Headset", Address: null, Percent: 55 }
            && EncoDeckBattery.Parse(Answer(Device("Buds", address: "aa:bb:cc:dd:ee:ff"), Part("left", 55)))?.Key == "bt:AABBCCDDEEFF"
            && EncoDeckBattery.Parse(Answer(Device("Buds", address: "000000000000"), Part("left", 55)))?.Key == "encodeck:Buds");

        check("EncoDeck: rejects non-ready connections, missing device/levels, out-of-range parts, wrong schema and invalid JSON",
            EncoDeckBattery.Parse(Answer(Device("OPPO Enco X4", connection: "AudioConnected"), Part("left", 80))) is null
            && EncoDeckBattery.Parse(Answer(Device("OPPO Enco X4", connection: "Disconnected"), Part("left", 80))) is null
            && EncoDeckBattery.Parse("{\"schema\":1,\"revision\":0,\"device\":null,\"battery\":{}}") is null
            && EncoDeckBattery.Parse(Answer(Device("OPPO Enco X4"), "")) is null
            && EncoDeckBattery.Parse(Answer(Device("OPPO Enco X4"), Part("left", 101) + "," + Part("right", 90))) is { Parts.Count: 1, Percent: 90 }
            && EncoDeckBattery.Parse(Answer(Device("OPPO Enco X4"), Part("left", 80)).Replace("\"schema\":1", "\"schema\":2")) is null
            && EncoDeckBattery.Parse("busy") is null && EncoDeckBattery.Parse("") is null && EncoDeckBattery.Parse("[1]") is null);

        var windows = new DeviceBattery("bt:AABBCCDDEEFF", "OPPO Enco X4", DeviceKind.Earbuds, DeviceSource.Bluetooth, 70) { Address = "AABBCCDDEEFF" };
        var roster = new DeviceRoster();
        roster.Set(DeviceSource.Bluetooth, [windows]);
        roster.Set(DeviceSource.EncoDeck, [buds!]);
        bool tookOver = roster.All is [{ Source: DeviceSource.EncoDeck, Parts.Count: 3, Key: "bt:AABBCCDDEEFF" }];
        bool beatsGatt = DeviceRoster.Merge([windows with { Source = DeviceSource.Gatt }, buds!]) is [{ Source: DeviceSource.EncoDeck }];
        roster.Set(DeviceSource.EncoDeck, []);
        check("EncoDeck roster: overrides Bluetooth and GATT with parts, and falls back to Windows level when closed",
            tookOver && beatsGatt && roster.All is [{ Source: DeviceSource.Bluetooth, Percent: 70 }]);
    }
}
