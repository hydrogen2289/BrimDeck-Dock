using BrimDeck.Core;

// Phone Link Start card parsing and Phone Link <-> Bluetooth roster merging, key retention, persistence and ambiguity guards.
static class PhoneLinkMergeTests
{
    private static string Card(params string[] fields) => "{\"body\":[" + string.Join(",", fields) + "]}";
    private static string Text(string text) => "{\"type\":\"TextBlock\",\"text\":\"" + text + "\"}";
    private static string Tip(string text) => "{\"type\":\"TextBlock\",\"tooltip\":\"" + text + "\"}";
    private static string Speak(string text) => "{\"type\":\"TextBlock\",\"speak\":\"" + text + "\"}";

    private static DeviceBattery Link(int percent, string name = "Xiaomi 13 Ultra", bool charging = false)
        => new("phonelink:" + name.Replace(" ", "", StringComparison.Ordinal).ToLowerInvariant(), name, DeviceKind.Phone, DeviceSource.PhoneLink, percent) { Charging = charging };
    private static DeviceBattery Bt(string address, string name, int? percent, DeviceKind kind = DeviceKind.Phone)
        => new("bt:" + address, name, kind, DeviceSource.Bluetooth, percent) { Address = address };

    public static void Run(Action<string, bool> check)
    {
        CardParsing(check);
        MergeAndPersistence(check);
    }

    private static void CardParsing(Action<string, bool> check)
    {
        check("Phone Link card: parses name, percent and charging (Simplified/Traditional Chinese, negation wins over charging)",
            PhoneLinkCard.Parse(Card(Text("Xiaomi 13 Ultra"), Text("87%"), Tip("正在充电"))) is { Name: "Xiaomi 13 Ultra", Percent: 87, Charging: true }
            && PhoneLinkCard.Parse(Card(Text("Pixel 8"), Text("74%"), Tip("正在充電"))) is { Charging: true }
            && PhoneLinkCard.Parse(Card(Text("Pixel 8"), Text("64%"), Tip("未充电"))) is { Percent: 64, Charging: false }
            && PhoneLinkCard.Parse(Card(Text("Pixel 8"), Text("31%"), Tip("Discharging"))) is { Charging: false }
            && PhoneLinkCard.Parse(Card(Text("Pixel 8"), Text("52%"), Tip("未充电"), Tip("charging"))) is { Charging: false });

        check("Phone Link card: extracts phone name from spoken line, rejects UI/status/figure strings, and keeps valid model names containing UI words",
            PhoneLinkCard.Parse(Card(Speak("Pixel 8 Pro - 已连接到你的电脑"), Text("90%"))) is { Name: "Pixel 8 Pro", Percent: 90 }
            && PhoneLinkCard.Parse(Card(Speak("Xiaomi 13 Ultra - connected to your PC"), Text("45%"))) is { Name: "Xiaomi 13 Ultra" }
            && PhoneLinkCard.Parse(Card(Text("短信"), Text("打开“手机连接”以重新连接移动设备"), Text("电池状态不可用"), Text("58%"))) is { Percent: 58, Name.Length: > 0 } unnamed && unnamed.Name != "短信"
            && PhoneLinkCard.Parse(Card(Text("83%"), Tip("正在充电"))) is { Percent: 83 } chargingOnly && chargingOnly.Name != "正在充电" && chargingOnly.Name != "charging"
            && PhoneLinkCard.Parse(Card(Text("电池 - 83%"), Text("61%"))) is { Percent: 61 } labelled && !labelled.Name.Contains("电池", StringComparison.Ordinal)
            && PhoneLinkCard.Parse(Card(Text("Callie's iPhone"), Text("77%"))) is { Name: "Callie's iPhone", Percent: 77 }
            && PhoneLinkCard.Parse(Card(Speak("OnePlus Open - connected to your PC"), Text("63%"))) is { Name: "OnePlus Open", Percent: 63 });

        check("Phone Link card: rejects disconnected, missing/out-of-range percent, and malformed JSON; accepts 0..100 and spaced percent",
            PhoneLinkCard.Parse(Card(Speak("Xiaomi 13 Ultra - 已从电脑断开连接"), Tip("电池状态不可用"))) is null
            && PhoneLinkCard.Parse(Card(Text("Xiaomi 13 Ultra"), Text("短信"))) is null
            && PhoneLinkCard.Parse(null) is null && PhoneLinkCard.Parse("") is null && PhoneLinkCard.Parse("{not json") is null && PhoneLinkCard.Parse("[]") is null
            && PhoneLinkCard.Parse(Card(Text("X"), Text("0%"))) is { Percent: 0 }
            && PhoneLinkCard.Parse(Card(Text("X"), Text("100%"))) is { Percent: 100 }
            && PhoneLinkCard.Parse(Card(Text("X"), Text("140%"))) is null && PhoneLinkCard.Parse(Card(Text("X"), Text("87"))) is null
            && PhoneLinkCard.Parse(Card(Text("87 %"), Text("40%"))) is { Percent: 87 });

        var stamp = new DateTime(2026, 11, 16, 14, 33, 27, DateTimeKind.Utc);
        check("Phone Link card: freshness and liveness thresholds",
            PhoneLinkCard.IsCurrent(stamp, stamp, force: false) && !PhoneLinkCard.IsCurrent(stamp.AddSeconds(1), stamp, force: false)
            && !PhoneLinkCard.IsCurrent(stamp, null, force: false) && !PhoneLinkCard.IsCurrent(stamp, stamp, force: true)
            && !PhoneLinkCard.Expired(TimeSpan.FromMinutes(119)) && PhoneLinkCard.Expired(TimeSpan.FromMinutes(121))
            && !PhoneLinkCard.NeedsLiveness(TimeSpan.FromMinutes(29)) && PhoneLinkCard.NeedsLiveness(TimeSpan.FromMinutes(31)));
    }

    private static void MergeAndPersistence(Action<string, bool> check)
    {
        var linked = Link(87, charging: true);
        var bluetooth = Bt("AABBCCDDEEFF", "Xiaomi 13 Ultra", 80);
        var merged = DeviceRoster.Merge([linked, bluetooth]);
        check("Phone Link merge: primary reading replaces Bluetooth phone while keeping its Bluetooth key and address",
            merged is [{ Source: DeviceSource.PhoneLink, Percent: 87, Charging: true, Key: "bt:AABBCCDDEEFF", Address: "AABBCCDDEEFF" }]
            && DeviceRoster.Merge([bluetooth]) is [{ Source: DeviceSource.Bluetooth, Percent: 80 }]
            && DeviceRoster.Merge([linked, bluetooth, bluetooth with { Percent = 79 }]) is [{ Key: "bt:AABBCCDDEEFF", Percent: 87 }]
            && DeviceRoster.Merge([linked, Bt("001122334455", "MX Master 3S", 55, DeviceKind.Mouse)]).Count == 2);

        check("Phone Link identity: matches case/connection suffixes (5G/LTE), never merges distinct models or empty names, and has no read switch",
            DeviceRoster.Merge([linked, Bt("AABBCCDDEEFF", "Xiaomi 13 Ultra 5G", 79)]).Count == 1
            && DeviceRoster.Merge([Link(70, "Pixel 8"), Bt("112233445566", "Pixel 8 Pro", 66)]).Count == 2
            && DeviceRoster.Merge([linked, Bt("112233445566", "Pixel 8", 66)]).Count == 2
            && Devices.SamePhone("Xiaomi 13 Ultra", "XIAOMI 13 ultra") && !Devices.SamePhone("Galaxy S23", "Galaxy S23 Ultra")
            && !Devices.SamePhone("", "Pixel 8") && !Devices.SamePhone(null, null)
            && Devices.SourceName(DeviceSource.PhoneLink).Length > 0 && !DeviceLists.ReadSwitchable(DeviceSource.PhoneLink));

        var roster = new DeviceRoster();
        roster.Set(DeviceSource.Bluetooth, [bluetooth]);
        var btOnly = roster.All is [{ Source: DeviceSource.Bluetooth }];
        roster.Set(DeviceSource.PhoneLink, [linked]);
        var plWins = roster.All is [{ Source: DeviceSource.PhoneLink }];
        roster.Set(DeviceSource.Bluetooth, []);
        var keyHeld = roster.All is [{ Key: "bt:AABBCCDDEEFF", Source: DeviceSource.PhoneLink }];
        roster.Set(DeviceSource.Bluetooth, [bluetooth]);
        roster.Set(DeviceSource.PhoneLink, []);
        var btBack = roster.All is [{ Source: DeviceSource.Bluetooth }];
        roster.Set(DeviceSource.PhoneLink, [linked]);
        roster.Clear();
        roster.Set(DeviceSource.PhoneLink, [linked]);
        check("Phone Link lifecycle: takes over from Bluetooth, holds Bluetooth key over Wi-Fi and Clear, and falls back when closed",
            btOnly && plWins && keyHeld && btBack && roster.All is [{ Key: "bt:AABBCCDDEEFF" }]);

        var renamed = new DeviceRoster();
        renamed.Set(DeviceSource.PhoneLink, [Link(70)]);
        renamed.Set(DeviceSource.Bluetooth, [Bt("AABBCCDDEEFF", "Xiaomi 13 Ultra", 70)]);
        renamed.Set(DeviceSource.PhoneLink, [Link(70, "Xiaomi 13 Ultra 5G")]);
        renamed.Set(DeviceSource.Bluetooth, [Bt("112233445566", "Xiaomi 13 Ultra", 65)]);
        renamed.Set(DeviceSource.Bluetooth, []);
        var suffixed = new DeviceRoster();
        suffixed.Set(DeviceSource.PhoneLink, [Link(70)]);
        suffixed.Set(DeviceSource.Bluetooth, [Bt("AABBCCDDEEFF", "Xiaomi 13 Ultra", 70)]);
        suffixed.Set(DeviceSource.Bluetooth, []);
        suffixed.Set(DeviceSource.PhoneLink, [Link(70, "Xiaomi 13 Ultra 5G")]);
        suffixed.Set(DeviceSource.PhoneLink, [Link(70, "Xiaomi 13 Ultra LTE")]);
        check("Phone Link re-pairing & suffix changes: newer address wins and changing suffixes keep the key while Bluetooth is away",
            renamed.All is [{ Key: "bt:112233445566" }] && suffixed.All is [{ Key: "bt:AABBCCDDEEFF" }]);

        // Regression (#e6d324d4): settings survive restart on Wi-Fi with suffix and BT reconnect; ambiguous twins never merge or donate settings.
        var choices = new List<DeviceChoice>
        {
            new() { Key = bluetooth.Key, Name = bluetooth.Name, Kind = DeviceKind.Phone, Label = "My phone",
                Expanded = false, Collapsed = false, Color = "#123456", ChargeColor = "#654321" }
        };
        choices = System.Text.Json.JsonSerializer.Deserialize<List<DeviceChoice>>(System.Text.Json.JsonSerializer.Serialize(choices))!;
        var restarted = new DeviceRoster();
        restarted.Set(DeviceSource.PhoneLink, [Link(70, "Xiaomi 13 Ultra 5G")]);
        choices = DeviceLists.Adopt(restarted.All, choices) ?? choices;
        bool wifiAdopted = choices is [{ Label: "My phone", Color: "#123456", ChargeColor: "#654321" }]
            && choices[0].Key == restarted.All[0].Key
            && DeviceLists.Expanded(restarted.All, choices).Count == 0 && DeviceLists.Collapsed(restarted.All, choices).Count == 0;
        restarted.Set(DeviceSource.Bluetooth, [bluetooth]);
        choices = DeviceLists.Adopt(restarted.All, choices) ?? choices;
        check("Phone Link persistence: choices follow a Wi-Fi phone across restart and Bluetooth reconnection",
            wifiAdopted && choices is [{ Key: "bt:AABBCCDDEEFF", Expanded: false, Label: "My phone" }]);

        var twin = Bt("112233445566", bluetooth.Name, 23);
        var ambiguous = new DeviceRoster();
        ambiguous.Set(DeviceSource.Bluetooth, [bluetooth]);
        ambiguous.Set(DeviceSource.PhoneLink, [linked]);
        ambiguous.Set(DeviceSource.Bluetooth, [bluetooth, twin]);
        bool separate = ambiguous.All.Count == 3 && ambiguous.All.Any(d => d.Key == bluetooth.Key && d.Percent == 80)
            && ambiguous.All.Any(d => d.Key == twin.Key && d.Percent == 23) && ambiguous.All.Any(d => d.Key == linked.Key && d.Percent == 87);
        ambiguous.Set(DeviceSource.Bluetooth, []);
        var offlineTwins = new List<DeviceChoice>
        {
            new() { Key = bluetooth.Key, Name = bluetooth.Name, Kind = DeviceKind.Phone, Expanded = false },
            new() { Key = twin.Key, Name = twin.Name, Kind = DeviceKind.Phone, Expanded = true }
        };
        check("Phone Link ambiguity guard: two same-name addresses stay separate, discard earlier association, and never donate saved settings",
            separate && ambiguous.All is [{ Key: var k }] && k == linked.Key
            && DeviceLists.Adopt([Link(70, "Xiaomi 13 Ultra 5G")], offlineTwins) is null);
    }
}
