using BrimDeck.Core;

// The devices' batteries, core: kind classification, address/hardware extraction, roster merge/earlier readings,
// warning/low levels, and battery pace estimation.
static class DevicesTests
{
    public static void Run(Action<string, bool> check)
    {
        KindsAndIds(check);
        Roster(check);
        Earlier(check);
        LevelsAndPace(check);
    }

    private static void KindsAndIds(Action<string, bool> check)
    {
        check("Devices: Windows Bluetooth categories and earbuds name override give the kind",
            Devices.Kind("Input.Mouse", null, "MCHOSE A7 V2 Ultra+") == DeviceKind.Mouse
            && Devices.Kind("Input.Gaming.Gamepad", 964, "Xbox Wireless Controller") == DeviceKind.Controller
            && Devices.Kind("Input.Keyboard", null, "F99") == DeviceKind.Keyboard
            && Devices.Kind("Communication.Headset.Bluetooth", null, "WH-1000XM4") == DeviceKind.Headphones
            && Devices.Kind("Communication.Headset.Bluetooth", null, "OPPO Enco X3") == DeviceKind.Earbuds
            && Devices.Kind("Communication.Headset.Bluetooth", null, "AirPods Pro") == DeviceKind.Earbuds);
        check("Devices: LE appearance and phone category classify mouse, keyboard, controller, pen, earbuds, headphones and phone",
            Devices.Kind(null, 0x03C2, "x") == DeviceKind.Mouse && Devices.Kind(null, 0x03C1, "x") == DeviceKind.Keyboard
            && Devices.Kind(null, 0x03C4, "x") == DeviceKind.Controller && Devices.Kind(null, 0x03C7, "x") == DeviceKind.Pen
            && Devices.Kind(null, 0x0941, "x") == DeviceKind.Earbuds && Devices.Kind(null, 0x0943, "x") == DeviceKind.Headphones
            && Devices.Kind("Communication.Phone", null, "Pixel 8") == DeviceKind.Phone && Devices.Kind(null, 0x0040, "iPhone") == DeviceKind.Phone
            && Devices.Rank(DeviceKind.Phone) < Devices.Rank(DeviceKind.Other));
        check("Devices: Chinese and English names give the kind without matching substrings inside other words",
            Devices.Named("罗技无线鼠标") == DeviceKind.Mouse && Devices.Named("Logitech MX Keys") == DeviceKind.Keyboard
            && Devices.Named("Surface Pen") == DeviceKind.Pen && Devices.Named("DualSense Wireless Controller") == DeviceKind.Controller
            && Devices.Named("Razer BlackShark V2 Pro") == DeviceKind.Headphones && Devices.Named("Razer BlackWidow V3 Pro") == DeviceKind.Keyboard
            && Devices.Named("OpenRGB hub") is null && Devices.Named("联想笔记本") is null && Devices.Kind(null, null, "F99 MAX Dongle") == DeviceKind.Other);
        check("Devices: Bluetooth address and VID:PID extraction from LE, classic, endpoint and USB ids",
            Devices.AddressIn(@"BTHLE\Dev_cd5994078968\7&2dd3ebc8&0&cd5994078968") == "CD5994078968"
            && Devices.AddressIn(@"BTHENUM\{0000111e-0000-1000-8000-00805f9b34fb}_VID&0002054c_PID&0d58\7&8ee6b29&0&8099E7C236A8_C00000000") == "8099E7C236A8"
            && Devices.AddressIn("Bluetooth#Bluetooth3c:91:80:12:34:56-cd:59:94:07:89:68") == "CD5994078968"
            && Devices.AddressIn(@"BTH\MS_BTHLE\6&19f74fd8&0&3") is null && Devices.AddressIn(null) is null
            && Devices.HardwareIn(@"BTHLEDevice\{00001812-0000-1000-8000-00805f9b34fb}_Dev_VID&02045e_PID&0b13_REV&0517_0c3526eaff88\8&1") == "045E:0B13"
            && Devices.HardwareIn(@"BTHENUM\{0000111e}_VID&0002054c_PID&0d58\7&8") == "054C:0D58"
            && Devices.HardwareIn(@"HID\VID_046D&PID_C52B&MI_02&Col01\8&1") == "046D:C52B" && Devices.Hardware(0x45E, 0xB13) == "045E:0B13");
    }

    private static DeviceBattery Bt(string address, int? percent, string name = "Mouse", DeviceKind kind = DeviceKind.Mouse) =>
        new("bt:" + address, name, kind, DeviceSource.Bluetooth, percent) { Address = address };

    private static bool Nearly(TimeSpan actual, TimeSpan expected) => Math.Abs((actual - expected).TotalSeconds) < 1;

    // Observe on TickEvery, as the app's pace timer does, so the device stays in view.
    private static void Watch(DeviceBatteryPace pace, DeviceBattery device, DateTimeOffset from, DateTimeOffset to)
    {
        for (var at = from; ; )
        {
            pace.Observe([device], at);
            if (at >= to) break;
            var next = at + DeviceBatteryPace.TickEvery;
            at = next < to ? next : to;
        }
    }

    // Watches a device whose percent moves by 1 every step, from one percent to another, as the app's pace timer would.
    private static DateTimeOffset Drain(DeviceBatteryPace pace, DeviceBattery device, DateTimeOffset at, int from, int to, TimeSpan step)
    {
        int percent = from;
        pace.Observe([device with { Percent = percent }], at);
        while (percent != to)
        {
            Watch(pace, device with { Percent = percent }, at, at + step);
            at += step;
            percent += to > from ? 1 : -1;
            pace.Observe([device with { Percent = percent }], at);
        }
        return at;
    }

    private static void Roster(Action<string, bool> check)
    {
        var roster = new DeviceRoster();
        var initial = roster.Set(DeviceSource.Bluetooth, [Bt("AA", 50), Bt("BB", null, "Buds", DeviceKind.Earbuds)]);
        var sameAgain = !roster.Set(DeviceSource.Bluetooth, [Bt("AA", 50), Bt("BB", null, "Buds", DeviceKind.Earbuds)]);
        var before = roster.All;
        var levelChanged = roster.Set(DeviceSource.Bluetooth, [Bt("AA", 48), Bt("BB", null, "Buds", DeviceKind.Earbuds)])
            && !ReferenceEquals(before, roster.All) && roster.All.Single(d => d.Key == "bt:AA").Percent == 48
            && roster.Set(DeviceSource.Bluetooth, [Bt("AA", 48) with { Charging = true }, Bt("BB", null, "Buds", DeviceKind.Earbuds)])
            && roster.All.Single(d => d.Key == "bt:AA").Charging;
        check("Devices roster: populates, ignores identical updates, and emits a new list on level or charging change",
            initial && sameAgain && levelChanged);

        roster.Set(DeviceSource.Bluetooth, [Bt("AA", 50), Bt("BB", null, "Buds", DeviceKind.Earbuds)]);
        roster.Set(DeviceSource.Gatt, [new DeviceBattery("bt:BB", "Buds", DeviceKind.Earbuds, DeviceSource.Gatt, 70) { Address = "BB" }]);
        roster.Set(DeviceSource.Logitech, [new DeviceBattery("hidpp:1", "MX Master 3", DeviceKind.Mouse, DeviceSource.Logitech, 85) { Address = "AA", Charging = true }]);
        var aa = roster.All.Single(d => d.Key == "bt:AA");
        check("Devices roster: GATT fills missing Bluetooth level and more exact vendor source wins while keeping Bluetooth key",
            roster.All.Count == 2 && roster.All.Single(d => d.Key == "bt:BB").Percent == 70
            && aa.Source == DeviceSource.Logitech && aa.Percent == 85 && aa.Charging && aa.Name == "MX Master 3");

        roster.Set(DeviceSource.Gaming, [new DeviceBattery("gip:x", "Xbox", DeviceKind.Controller, DeviceSource.Gaming, 40) { Hardware = "045E:0B13" }]);
        roster.Set(DeviceSource.Bluetooth, [Bt("AA", 50), Bt("BB", null, "Buds", DeviceKind.Earbuds), Bt("CC", 100, "Xbox Wireless Controller", DeviceKind.Controller) with { Hardware = "045E:0B13" }]);
        check("Devices roster: Gaming+Bluetooth controller merges and ordering is by kind then name",
            roster.All.Count(d => d.Kind == DeviceKind.Controller) == 1
            && roster.All.Select(d => d.Kind).SequenceEqual([DeviceKind.Mouse, DeviceKind.Earbuds, DeviceKind.Controller]));
        roster.Set(DeviceSource.Logitech, []);
        check("Devices roster: emptying one source restores fallback source",
            roster.All.Single(d => d.Key == "bt:AA").Source == DeviceSource.Bluetooth);

        var two = DeviceRoster.Merge([
            new DeviceBattery("ps:1", "DualSense", DeviceKind.Controller, DeviceSource.Sony, 40) { Hardware = "054C:0CE6" },
            new DeviceBattery("ps:2", "DualSense", DeviceKind.Controller, DeviceSource.Sony, 90) { Hardware = "054C:0CE6" },
            Bt("X1", null, "DualSense Wireless Controller", DeviceKind.Controller) with { Hardware = "054C:0CE6" },
            Bt("X2", null, "DualSense Wireless Controller", DeviceKind.Controller) with { Hardware = "054C:0CE6" }]);
        var chain = DeviceRoster.Merge([Bt("AA", null), new DeviceBattery("logitech:1", "M", DeviceKind.Mouse, DeviceSource.Logitech, 50) { Address = "AA" },
            new DeviceBattery("logitech:1", "M", DeviceKind.Mouse, DeviceSource.Hid, 49)]);
        var charge = new DeviceBattery("hid:m", "M", DeviceKind.Mouse, DeviceSource.Hid, null) { Address = "AA", Charging = true };
        var parts = new DeviceBattery("bt:DD", "AirPods", DeviceKind.Earbuds, DeviceSource.Apple, 90)
            { Parts = [new(BatteryPart.Left, 80, false), new(BatteryPart.Right, 60, false), new(BatteryPart.Case, 10, false)] };
        check("Devices merge: identical dual controllers stay separate, chained sources merge, active HID charging pairs with BT level, earbuds lowest ignores case",
            two.Count == 4 && chain is [{ Key: "bt:AA", Percent: 50 }]
            && DeviceRoster.Merge([Bt("AA", 57), charge]) is [{ Percent: 57, Charging: true }]
            && DeviceRoster.Merge([Bt("AA", 57), charge with { Asleep = true }]) is [{ Percent: 57, Charging: false }]
            && parts.Lowest == 60 && Bt("EE", null).Lowest is null);
    }

    private static void Earlier(Action<string, bool> check)
    {
        var earlier = new List<DeviceBattery> { Bt("AA", 60), Bt("BB", 40, "Buds", DeviceKind.Earbuds), Bt("CC", null, "Pad", DeviceKind.Controller) };
        var beforeAny = DeviceRoster.WithEarlier([], earlier);
        var mixed = DeviceRoster.WithEarlier([Bt("AA", 58), Bt("BB", null, "Buds", DeviceKind.Earbuds)], earlier);
        var ordered = DeviceRoster.WithEarlier([Bt("DD", 90, "Keys", DeviceKind.Keyboard)], earlier);
        IReadOnlyList<DeviceBattery> now = [Bt("AA", 58)];
        check("Devices earlier: shows previous readings marked, replaces when live arrives, preserves order and marks Same diff",
            beforeAny.Count == 2 && beforeAny.All(d => d.Earlier) && beforeAny.Select(d => d.Key).SequenceEqual(["bt:AA", "bt:BB"])
            && mixed.Single(d => d.Key == "bt:AA") is { Percent: 58, Earlier: false }
            && mixed.Single(d => d.Key == "bt:BB") is { Percent: 40, Earlier: true }
            && ordered.Select(d => d.Kind).SequenceEqual([DeviceKind.Mouse, DeviceKind.Keyboard, DeviceKind.Earbuds])
            && ReferenceEquals(DeviceRoster.WithEarlier(now, []), now)
            && !Bt("AA", 60).Same(Bt("AA", 60) with { Earlier = true }));
    }

    private static void LevelsAndPace(Action<string, bool> check)
    {
        check("Devices levels & figures: critical/warning/normal thresholds, charging/null never low, figure clamping",
            Devices.Level(15, false, 25, 15) == MemoryLevel.Critical && Devices.Level(16, false, 25, 15) == MemoryLevel.Elevated
            && Devices.Level(25, false, 25, 15) == MemoryLevel.Elevated && Devices.Level(26, false, 25, 15) == MemoryLevel.Normal
            && Devices.Level(3, true, 25, 15) == MemoryLevel.Normal && Devices.Level(null, false, 25, 15) == MemoryLevel.Normal
            && Devices.Figure(42) == "42%" && Devices.Figure(null) == "—" && Devices.Figure(130) == "100%");

        var pace = new DeviceBatteryPace();
        var start = new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);
        var mouse = Bt("AA", 80);
        string Collecting() => Loc.T("正在收集电量数据…", "Collecting battery data…");
        bool NotCollecting(string? status) => status is { Length: > 0 } && status != Collecting();

        // Without a learned rate the estimate is the slope over elapsed time, as before.
        pace.Observe([mouse], start);
        var oneSample = pace.Of(mouse, start) is { TimeLeft: null, TimeToFull: null } && pace.Status(mouse, start) == Collecting();
        pace.Observe([mouse with { Percent = 70 }], start.AddMinutes(2));
        var shortSpan = pace.Of(mouse with { Percent = 70 }, start.AddMinutes(2)).TimeLeft is null;
        pace.Observe([mouse with { Percent = 60 }], start.AddMinutes(10));
        var left = pace.Of(mouse with { Percent = 60 }, start.AddMinutes(10));
        // 20 % in 10 minutes -> 120 %/h -> 60 / 120 = 0.5 h.
        check("Devices pace: without a learned rate, waits for sufficient span, then uses the elapsed-time slope",
            oneSample && shortSpan && left is { TimeLeft: var tl, TimeToFull: null } && tl == TimeSpan.FromMinutes(30)
            && pace.Status(mouse with { Percent = 60 }, start.AddMinutes(10)) is { } s && s.Contains("30", StringComparison.Ordinal));

        var charging = mouse with { Percent = 40, Charging = true };
        pace.Observe([charging], start.AddHours(1));
        // A mode change on a known device is not collecting; time-to-full waits for a charge slope.
        var freshCharge = pace.Of(charging, start.AddHours(1)) is { TimeLeft: null, TimeToFull: null } && pace.Status(charging, start.AddHours(1)) is null;
        pace.Observe([charging with { Percent = 70 }], start.AddHours(1).AddMinutes(6));
        var full = pace.Of(charging with { Percent = 70 }, start.AddHours(1).AddMinutes(6));
        check("Devices pace: charge mode resets and computes time to full; stepped readings are never estimated",
            freshCharge && full is { TimeToFull: var ttf, TimeLeft: null } && ttf == TimeSpan.FromMinutes(6)
            && pace.Of(mouse with { Percent = 50, Accuracy = BatteryAccuracy.Steps }, start.AddHours(2)) is { TimeLeft: null, TimeToFull: null }
            && pace.Status(mouse with { Percent = 50, Accuracy = BatteryAccuracy.Steps }, start.AddHours(2)) is null);

        pace.Clear();
        var kept = new DeviceBatteryPace();
        kept.Observe([mouse], start);
        kept.Observe([mouse with { Percent = 60 }], start.AddMinutes(10));
        var roundTrip = DeviceBatteryPace.FromFile(kept.Serialize(), start.AddMinutes(10));
        var nulls = DeviceBatteryPace.FromFile("[null, {\"key\":\"bt:AA\",\"samples\":[null,{\"at\":\"2026-03-01T12:00:00+00:00\",\"percent\":80,\"charging\":false}]}]", start);
        // A file from an earlier build, with fields that are no longer used, still loads.
        var older = DeviceBatteryPace.FromFile("[{\"key\":\"bt:AA\",\"activeHours\":2.5,\"samples\":[{\"at\":\"2026-03-01T12:00:00+00:00\",\"percent\":80,\"charging\":false,\"activeHours\":0},{\"at\":\"2026-03-01T12:10:00+00:00\",\"percent\":60,\"charging\":false,\"activeHours\":0.1}]}]", start.AddMinutes(10));
        check("Devices pace: clear resets, serialization round-trips cleanly, null samples are skipped, and older files load",
            pace.Of(mouse with { Percent = 60 }, start.AddMinutes(10)).TimeLeft is null
            && roundTrip.Of(mouse with { Percent = 60 }, start.AddMinutes(10)).TimeLeft == TimeSpan.FromMinutes(30) && !roundTrip.Dirty
            && nulls.Serialize().Contains("\"percent\": 80", StringComparison.Ordinal)
            && older.Of(mouse with { Percent = 60 }, start.AddMinutes(10)).TimeLeft == TimeSpan.FromMinutes(30));

        // A learned rate: the first change only starts an interval; each interval seen end to end moves the hours per percent by
        // RateWeight.
        var ema = new DeviceBatteryPace();
        var at = Drain(ema, mouse, start, 90, 88, TimeSpan.FromMinutes(30));
        var firstRate = ema.Of(mouse with { Percent = 88 }, at).TimeLeft is { } fr && Nearly(fr, TimeSpan.FromHours(44));
        at = Drain(ema, mouse, at, 88, 87, TimeSpan.FromMinutes(15));
        // 0.5 h per %, then an interval of 0.25 h: 0.5 + 0.25 * (0.25 - 0.5) = 0.4375 h per % -> 87 * 0.4375 = 38.06 h, in hours.
        var emaLeft = ema.Of(mouse with { Percent = 87 }, at).TimeLeft is { } el && Nearly(el, TimeSpan.FromHours(87 * 0.4375));
        var emaStatus = ema.Status(mouse with { Percent = 87 }, at) == Loc.T("约 38 小时 可用", "~38 h left");
        // An interval with a gap longer than MaxAway does not teach: it stays 0.4375 h per %.
        var gapAt = at;
        Watch(ema, mouse with { Percent = 87 }, gapAt, gapAt.AddMinutes(2));
        Watch(ema, mouse with { Percent = 87 }, gapAt.AddMinutes(5), gapAt.AddMinutes(10));
        ema.Observe([mouse with { Percent = 86 }], gapAt.AddMinutes(10));
        var gapIgnored = ema.Of(mouse with { Percent = 86 }, gapAt.AddMinutes(10)).TimeLeft is { } gl && Nearly(gl, TimeSpan.FromHours(86 * 0.4375));
        // After a pause (estimates off, or nothing read) the next change does not teach either.
        var pauseAt = gapAt.AddMinutes(10);
        Watch(ema, mouse with { Percent = 86 }, pauseAt, pauseAt.AddMinutes(5));
        ema.Pause();
        Watch(ema, mouse with { Percent = 86 }, pauseAt.AddMinutes(6), pauseAt.AddMinutes(8));
        ema.Observe([mouse with { Percent = 85 }], pauseAt.AddMinutes(8));
        var pauseIgnored = ema.Of(mouse with { Percent = 85 }, pauseAt.AddMinutes(8)).TimeLeft is { } pl && Nearly(pl, TimeSpan.FromHours(85 * 0.4375));
        var emaKept = DeviceBatteryPace.FromFile(ema.Serialize(), pauseAt.AddMinutes(8)).Of(mouse with { Percent = 85 }, pauseAt.AddMinutes(8)).TimeLeft is { } ek && Nearly(ek, TimeSpan.FromHours(85 * 0.4375));
        check("Devices pace: a learned rate follows seen intervals by a moving average, gaps and pauses do not teach, and it is kept in the file",
            firstRate && emaLeft && emaStatus && gapIgnored && pauseIgnored && emaKept);

        // A meter that wavers by a percent and comes back teaches nothing, a short interval cannot multiply the rate, and a rise
        // of more than a percent (a recharge the device does not report) starts over.
        var wobble = new DeviceBatteryPace();
        var w = Drain(wobble, mouse, start, 90, 88, TimeSpan.FromHours(1));
        void Step(int percent, DateTimeOffset from, DateTimeOffset to)
        {
            Watch(wobble, mouse with { Percent = percent }, from, to);
            wobble.Observe([mouse with { Percent = percent }], to);
        }
        Watch(wobble, mouse with { Percent = 88 }, w, w.AddMinutes(30));
        Step(89, w.AddMinutes(30), w.AddMinutes(30));
        Step(89, w.AddMinutes(30), w.AddMinutes(33));
        Step(88, w.AddMinutes(33), w.AddMinutes(33));
        Watch(wobble, mouse with { Percent = 88 }, w.AddMinutes(33), w.AddHours(1));
        Step(87, w.AddHours(1), w.AddHours(1));
        // 88 -> 89 -> 88 is the meter wavering: the interval runs from 88 to 87 over the whole hour, still 1 h per % -> 87 h.
        var wavered = wobble.Of(mouse with { Percent = 87 }, w.AddHours(1)).TimeLeft is { } wl && Nearly(wl, TimeSpan.FromHours(87));
        var shortAt = w.AddHours(1).AddMinutes(3);
        Watch(wobble, mouse with { Percent = 87 }, w.AddHours(1), shortAt);
        Step(86, shortAt, shortAt);
        // A 3-minute interval: 1 + 0.25 * (0.05 - 1) = 0.7625 h per % -> 86 * 0.7625 = 65.6 h. Averaging the rate would give
        // 1 + 0.25 * (20 - 1) = 5.75 %/h, about 15 h.
        var cutShort = wobble.Of(mouse with { Percent = 86 }, shortAt).TimeLeft is { } sl && Nearly(sl, TimeSpan.FromHours(86 * 0.7625));
        var rechargeAt = shortAt.AddMinutes(1);
        Watch(wobble, mouse with { Percent = 86 }, shortAt, rechargeAt);
        Step(95, rechargeAt, rechargeAt);
        Watch(wobble, mouse with { Percent = 95 }, rechargeAt, rechargeAt.AddMinutes(30));
        Step(94, rechargeAt.AddMinutes(30), rechargeAt.AddMinutes(30));
        // The 30 minutes from 95 to 94 do not teach: where within 95 % the charge stood is unknown. Still 0.7625 h per %.
        var restarted = wobble.Of(mouse with { Percent = 94 }, rechargeAt.AddMinutes(30)).TimeLeft is { } rl && Nearly(rl, TimeSpan.FromHours(94 * 0.7625));
        check("Devices pace: a wavering meter does not teach, a short interval moves hours per percent, and a rise starts over",
            wavered && cutShort && restarted);

        // Ticks exactly MaxAway apart keep the device in view; a second more is a gap and nothing is learned.
        bool LearnsWith(TimeSpan tick)
        {
            var paced = new DeviceBatteryPace();
            var t = start;
            paced.Observe([mouse with { Percent = 90 }], t);
            t += tick; paced.Observe([mouse with { Percent = 89 }], t);
            t += tick; paced.Observe([mouse with { Percent = 89 }], t);
            t += tick; paced.Observe([mouse with { Percent = 88 }], t);
            return !paced.Serialize().Contains("\"dischargeRate\": null", StringComparison.Ordinal);
        }
        check("Devices pace: a tick of exactly MaxAway counts as in view, a longer one is a gap",
            LearnsWith(DeviceBatteryPace.MaxAway) && !LearnsWith(DeviceBatteryPace.MaxAway + TimeSpan.FromSeconds(1)));

        // A mouse shown all day, PC off at night: day 1, 9:00 to 18:00, 100 % to 90 %; day 2, 10:00, 89 %. No jump overnight.
        var day = new DeviceBatteryPace();
        var nine = new DateTimeOffset(2026, 3, 2, 9, 0, 0, TimeSpan.Zero);
        var evening = Drain(day, mouse, nine, 100, 90, TimeSpan.FromMinutes(54));
        // 10 % over 9 h -> about 1.11 %/h -> 90 / (10 / 9) = 81 h.
        var dayOne = day.Of(mouse with { Percent = 90 }, evening).TimeLeft is { } d1 && Nearly(d1, TimeSpan.FromHours(81))
            && day.Status(mouse with { Percent = 90 }, evening) == Loc.T("约 81 小时 可用", "~81 h left");
        var morning = nine.AddHours(25);
        day.Observe([mouse with { Percent = 89 }], morning);
        // The night is a gap: the rate is unchanged, 89 / (10 / 9) = 80.1 h, and a reconnect is never collecting.
        var dayTwo = day.Of(mouse with { Percent = 89 }, morning).TimeLeft is { } d2 && Nearly(d2, TimeSpan.FromHours(80.1))
            && NotCollecting(day.Status(mouse with { Percent = 89 }, morning));
        check("Devices pace: a mouse with the PC off at night keeps its estimate in hours of use (about 81 h, then 80 h)", dayOne && dayTwo);

        // Headphones at 60 % in a drawer for 5 days, then used 2 h down to 50 %: about 10 h, not weeks.
        var drawer = new DeviceBatteryPace();
        var headphones = Bt("CC", 60, "Headset", DeviceKind.Headphones);
        drawer.Observe([headphones], start);
        var used = Drain(drawer, headphones, start.AddDays(5), 60, 50, TimeSpan.FromMinutes(12));
        check("Devices pace: a headset left in a drawer gives about 10 h once it is used",
            drawer.Of(headphones with { Percent = 50 }, used).TimeLeft is { } hl && Nearly(hl, TimeSpan.FromHours(10)));

        // Clear readings drops the learned rate too, so the device collects again.
        day.Clear();
        day.Observe([mouse with { Percent = 88 }], morning.AddHours(1));
        check("Devices pace: clearing readings drops the learned rate and starts collecting again",
            day.Of(mouse with { Percent = 88 }, morning.AddHours(1)) is { TimeLeft: null, TimeToFull: null }
            && day.Status(mouse with { Percent = 88 }, morning.AddHours(1)) == Collecting());

        // Regressions (c31b4422): case recharge / unreported cable charge resets slope, multi-day discharge estimates, full/slow stop collecting.
        var buds = new DeviceBatteryPace();
        var earbuds = Bt("BB", 70, "Buds", DeviceKind.Earbuds);
        buds.Observe([earbuds], start);
        buds.Observe([earbuds with { Percent = 95 }], start.AddHours(3));
        Watch(buds, earbuds with { Percent = 95 }, start.AddHours(3), start.AddHours(3.5));
        buds.Observe([earbuds with { Percent = 90 }], start.AddHours(3.5));

        var cable = new DeviceBatteryPace();
        cable.Observe([mouse with { Percent = 20 }], start);
        cable.Observe([mouse with { Percent = 100 }], start.AddHours(1));
        Watch(cable, mouse with { Percent = 100 }, start.AddHours(1), start.AddHours(2));
        cable.Observe([mouse with { Percent = 95 }], start.AddHours(2));

        var keyboard = new DeviceBatteryPace();
        keyboard.Observe([mouse with { Percent = 80 }], start);
        for (int i = 1; i <= 10; i++)
        {
            Watch(keyboard, mouse with { Percent = 80 - (i - 1) }, start.AddHours(2 * (i - 1)), start.AddHours(2 * i));
            keyboard.Observe([mouse with { Percent = 80 - i }], start.AddHours(2 * i));
        }

        var plugged = new DeviceBatteryPace();
        var full100 = mouse with { Percent = 100, Charging = true };
        plugged.Observe([full100], start);

        var slow = new DeviceBatteryPace();
        slow.Observe([mouse with { Percent = 51 }], start);
        Watch(slow, mouse with { Percent = 51 }, start, start.AddHours(30));
        slow.Observe([mouse with { Percent = 50 }], start.AddHours(30));

        check("Devices pace: unseen recharge restarts slope, multi-day devices estimate, and full or overly slow slopes stop collecting",
            buds.Of(earbuds with { Percent = 90 }, start.AddHours(3.5)).TimeLeft is { } budsLeft && Nearly(budsLeft, TimeSpan.FromHours(9))
            && cable.Of(mouse with { Percent = 95 }, start.AddHours(2)).TimeLeft is { } cableLeft && Nearly(cableLeft, TimeSpan.FromHours(19))
            && keyboard.Of(mouse with { Percent = 70 }, start.AddHours(20)).TimeLeft is { } keyLeft && Nearly(keyLeft, TimeSpan.FromHours(140))
            && plugged.Status(full100, start.AddHours(1)) is null
            && slow.Status(mouse with { Percent = 50 }, start.AddHours(30)) is null
            && new DeviceBatteryPace().Status(mouse with { Percent = 50 }, start) == Collecting());

        // A reconnect bump starts a new slope; the fallback slope only uses the readings after the bump.
        var headset = Bt("CC", 60, "Headset", DeviceKind.Headphones);
        var bump = new DeviceBatteryPace();
        bump.Observe([headset], start);
        bump.Observe([headset with { Percent = 40 }], start.AddHours(20));
        bump.Observe([headset with { Percent = 45 }], start.AddHours(20).AddMinutes(5));
        Watch(bump, headset with { Percent = 45 }, start.AddHours(20).AddMinutes(5), start.AddHours(22));
        bump.Observe([headset with { Percent = 35 }], start.AddHours(22));
        var afterBump = bump.Of(headset with { Percent = 35 }, start.AddHours(22));
        check("Devices pace: a reverse bump starts a fresh session slope",
            afterBump.TimeLeft is { } bumpLeft && bumpLeft < TimeSpan.FromHours(12) && bumpLeft > TimeSpan.FromHours(5));

        // A device without a learned rate keeps an estimate after a reconnect and a bump, and never goes back to collecting.
        var hold = new DeviceBatteryPace();
        hold.Observe([mouse], start);
        var newDevice = hold.Status(mouse, start) == Collecting() && hold.Of(mouse, start) is { TimeLeft: null, TimeToFull: null };
        Watch(hold, mouse, start, start.AddMinutes(10));
        hold.Observe([mouse with { Percent = 60 }], start.AddMinutes(10));
        hold.Observe([mouse with { Percent = 58 }], start.AddHours(14));
        var afterReconnect = hold.Of(mouse with { Percent = 58 }, start.AddHours(14));
        hold.Observe([mouse with { Percent = 65 }], start.AddHours(14).AddMinutes(5));
        var afterHoldBump = hold.Of(mouse with { Percent = 65 }, start.AddHours(14).AddMinutes(5));
        // 22 % over 14 h elapsed: 58 / (22 / 14) h; after the bump the earlier slope is kept: 65 / (22 / 14) h.
        check("Devices pace: a new device collects, a reconnect keeps an estimate",
            newDevice
            && afterReconnect.TimeLeft is { } heldLeft && Nearly(heldLeft, TimeSpan.FromHours(58 / (22 / 14.0))) && afterReconnect.TimeToFull is null
            && NotCollecting(hold.Status(mouse with { Percent = 58 }, start.AddHours(14)))
            && afterHoldBump.TimeLeft is { } bumpHeld && Nearly(bumpHeld, TimeSpan.FromHours(65 / (22 / 14.0)))
            && NotCollecting(hold.Status(mouse with { Percent = 65 }, start.AddHours(14).AddMinutes(5))));
    }
}
