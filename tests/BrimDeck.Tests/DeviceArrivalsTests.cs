using BrimDeck.Core;

// The devices' notices (DeviceArrivals): which list changes tell that a device connected, charged, got low or ran low.
static class DeviceArrivalsTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
    private static DeviceBattery Mouse(int? percent, bool charging = false) => new("bt:AABBCCDDEEFF", "MX Master", DeviceKind.Mouse, DeviceSource.Bluetooth, percent) { Charging = charging };
    private static DeviceBattery Keys(int? percent) => new("hid:keys", "Keys", DeviceKind.Keyboard, DeviceSource.Hid, percent);

    public static void Run(Action<string, bool> check)
    {
        var arrivals = new DeviceArrivals();
        IReadOnlyList<DeviceEvent> See(IReadOnlyList<DeviceBattery> devices, bool settled, DateTimeOffset now) => arrivals.Observe(devices, settled, now, 30, 20);

        check("Device notices: unsettled and initial settled list emit nothing; new arrival emits Connected",
            See([Mouse(50)], false, Start).Count == 0
            && See([Mouse(50)], true, Start).Count == 0
            && See([Mouse(50), Keys(70)], true, Start.AddSeconds(5)) is [{ Kind: DeviceEventKind.Connected, Device.Key: "hid:keys" }]);

        var briefDrop = See([Mouse(50)], true, Start.AddSeconds(10)).Count == 0 && See([Mouse(50), Keys(70)], true, Start.AddSeconds(12)).Count == 0;
        See([Mouse(50)], true, Start.AddSeconds(20));
        check("Device notices: brief leave under Rejoin stays silent; returning at or after Rejoin emits Connected",
            briefDrop && See([Mouse(50), Keys(70)], true, Start.AddSeconds(20) + DeviceArrivals.Rejoin).Count == 1);

        var later = Start.AddMinutes(5);
        check("Device notices: charging threshold fires once, ignores uncharged rise and missing-reading gap",
            See([Mouse(75, true), Keys(70)], true, later).Count == 0
            && See([Mouse(80, true), Keys(70)], true, later.AddMinutes(1)) is [{ Kind: DeviceEventKind.Charged, Device.Percent: 80 }]
            && See([Mouse(85, true), Keys(70)], true, later.AddMinutes(2)).Count == 0
            && See([Mouse(70), Keys(70)], true, later.AddMinutes(3)).Count == 0
            && See([Mouse(90), Keys(70)], true, later.AddMinutes(4)).Count == 0
            && See([Mouse(null, true), Keys(70)], true, later.AddMinutes(5)).Count == 0
            && See([Mouse(95, true), Keys(70)], true, later.AddMinutes(6)).Count == 0);

        check("Device notices: low fires once with hysteresis, and charging under low stays silent",
            See([Mouse(95), Keys(20)], true, later.AddMinutes(7)) is [{ Kind: DeviceEventKind.Low, Device.Key: "hid:keys" }]
            && See([Mouse(95), Keys(15)], true, later.AddMinutes(8)).Count == 0
            && See([Mouse(95), Keys(40)], true, later.AddMinutes(9)).Count == 0
            && See([Mouse(95), Keys(18)], true, later.AddMinutes(10)).Count == 1
            && See([Mouse(30, true), Keys(18)], true, later.AddMinutes(11)).Count == 0
            && See([Mouse(20, true), Keys(18)], true, later.AddMinutes(12)).Count == 0);

        check("Device notices: warning fires once before low, and warns again only after rising above warning",
            See([Mouse(95), Keys(50)], true, later.AddMinutes(13)).Count == 0
            && See([Mouse(95), Keys(30)], true, later.AddMinutes(14)) is [{ Kind: DeviceEventKind.Warning, Device.Key: "hid:keys" }]
            && See([Mouse(95), Keys(25)], true, later.AddMinutes(15)).Count == 0
            && See([Mouse(95), Keys(20)], true, later.AddMinutes(16)) is [{ Kind: DeviceEventKind.Low, Device.Key: "hid:keys" }]
            && See([Mouse(95), Keys(28)], true, later.AddMinutes(17)).Count == 0
            && See([Mouse(95), Keys(26)], true, later.AddMinutes(18)).Count == 0
            && See([Mouse(95), Keys(31)], true, later.AddMinutes(19)).Count == 0
            && See([Mouse(95), Keys(29)], true, later.AddMinutes(19.5)) is [{ Kind: DeviceEventKind.Warning }]);

        var earbuds = new DeviceBattery("bt:112233445566", "Buds", DeviceKind.Earbuds, DeviceSource.Bluetooth, null)
            { Parts = [new(BatteryPart.Left, 78, true), new(BatteryPart.Right, 79, true), new(BatteryPart.Case, 40, false)] };
        See([earbuds], true, later.AddMinutes(20));
        var full = earbuds with { Parts = [new(BatteryPart.Left, 80, true), new(BatteryPart.Right, 81, true), new(BatteryPart.Case, 40, false)] };
        check("Device notices: earbuds charge by lowest bud, multi-device wake emits each, earlier readings are ignored, and unsettled resets",
            See([full], true, later.AddMinutes(21)) is [{ Kind: DeviceEventKind.Charged }]
            && See([full, Keys(70), Mouse(50)], true, later.AddMinutes(30)) is [{ Kind: DeviceEventKind.Connected }, { Kind: DeviceEventKind.Connected }]
            && See([full, Keys(70), Mouse(50), Mouse(50) with { Key = "x", Earlier = true }], true, later.AddMinutes(31)).Count == 0
            && See([], false, later.AddMinutes(32)).Count == 0
            && See([full, Keys(70), Mouse(50)], true, later.AddMinutes(33)).Count == 0);
    }
}
