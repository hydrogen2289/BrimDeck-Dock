using BrimDeck.Core;
using static BrandFamilyTests;

// XIBERIA / CROCIRIS mouse families: ds-mouse-hid (converse + identify + retry), iton/EX02 length-prefixed TLV,
// headset isolation and attempt/timeout safety limits.
static class XiberiaMouseTests
{
    private static byte[] Pad(int length, params byte[] head) => BrandFamilies.Frame(length, head);
    private static byte[] Hex(string text) => Convert.FromHexString(text.Replace(" ", ""));

    private sealed class FakeExchange(string key, Func<int, byte[]?> onRead, Action<byte[]>? onWrite = null) : IHidExchange
    {
        public string Key => key;
        public List<byte[]> Writes { get; } = [];
        public void Write(byte[] report) { Writes.Add(report); onWrite?.Invoke(report); }
        public byte[]? Read(int timeoutMs) => onRead(timeoutMs);
    }

    public static void Run(Action<string, bool> check)
    {
        DsMouse(check);
        DsMouseConverse(check);
        ItonEx02AndHeadset(check);
    }

    private static void DsMouse(Action<string, bool> check)
    {
        var x7Rx = Shape(0x36F9, 0xAA20, 0xFF0A, 1, 3, input: 65, output: 65, outputIds: [0x00], name: "X7 Receiver 8K");
        var x7ProMax = Shape(0x36F9, 0xAA23, 0xFF0A, 1, 3, input: 65, output: 65, outputIds: [0x00], name: "X7 Pro Max Gaming Mouse");
        var m7Cable = Shape(0x3554, 0x1111, 0xFF0A, 1, 3, input: 65, output: 65, outputIds: [0x00], name: "M7 Gaming Mouse");
        check("XIBERIA ds-mouse-hid collections: 0x36F9 & M7 (3554:1111/1112), Undeclared input-0 acceptance, naming, and foreign 0x3554 rejection",
            new[] { x7Rx, x7ProMax, Shape(0x36F9, 0xAA22, 0x0AFF, 0x0100, 3, 65, 65, outputIds: [0x00]), m7Cable, m7Cable with { Product = 0x1112 } }.All(s =>
                BrandFamilies.Find(s) is { Family.Brand: "XIBERIA mouse", Ways: [{ Name: "xiberia.ds-mouse", Transport: WayTransport.Converse, Undeclared: true, StripZero: false }] } f
                && f.Family.Kind(s) == DeviceKind.Mouse)
            && BrandFamilies.Find(x7ProMax)!.Value.Family.DisplayName(x7ProMax) == "XIBERIA X7 Pro Max"
            && BrandFamilies.Find(x7Rx)!.Value.Family.DisplayName(x7Rx) is null
            && BrandFamilies.Find(x7Rx with { OutputIds = new HashSet<byte>(), InputIds = new HashSet<byte> { 0x00 } }) is { Ways: [{ Name: "xiberia.ds-mouse" }] }
            && BrandFamilies.Find(x7ProMax with { OutputIds = new HashSet<byte>(), InputIds = new HashSet<byte>() }) is { Ways.Count: 0 }
            && BrandFamilies.Find(x7ProMax with { OutputIds = new HashSet<byte> { 0x01 }, InputIds = new HashSet<byte> { 0x00 } }) is { Ways.Count: 0 }
            && BrandFamilies.Find(x7ProMax with { InputLength = 64 }) is null && BrandFamilies.Find(x7ProMax with { UsagePage = 0xFF00 }) is null
            && BrandFamilies.Find(m7Cable with { Product = 0xF58A }) is null);

        var req = Xiberia.DsRequest();
        check("XIBERIA ds-mouse-hid protocol & Identify: wireless/wired/full/push/asleep/invalid replies and 0x14 paired model resolution",
            req.Length == 65 && req[..5].SequenceEqual(Hex("00 AA 12 00 00"))
            && Xiberia.DsBattery(Pad(65, Hex("00 55 12 1A 00 00 55 00 01 01"))) == new BatteryRead(85)
            && Xiberia.DsBattery(Pad(65, Hex("00 55 12 1A 00 00 55 00 01 FF"))) == new BatteryRead(85)
            && Xiberia.DsBattery(Pad(65, Hex("00 55 12 1A 00 01 3C 00 00 00"))) == new BatteryRead(60, true)
            && Xiberia.DsBattery(Pad(65, Hex("00 55 12 1A 00 01 00 01 00 00"))) == new BatteryRead(100, true)
            && Xiberia.DsBattery(Pad(65, Hex("00 55 12 00 00 01 4B"))) == new BatteryRead(75, true)
            && Xiberia.DsBattery(Pad(65, Hex("00 55 12 40 00 00 55 00 01 00"))) == new BatteryRead(85)
            && Xiberia.DsBattery(Pad(65, Hex("00 55 12 1A FF 00 55 00 01 01"))) == new BatteryRead(85)
            && Xiberia.DsBattery(Pad(65, Hex("00 55 12 1A 00 00 32 00 01 00"))) == new BatteryRead(null, Asleep: true)
            && Xiberia.DsBattery(req) is null && Xiberia.DsBattery(Pad(65, Hex("00 55 12 1A 00 00 00 00 00 00"))) is null
            && Xiberia.DsBattery(Pad(65, Hex("00 55 12 1A 00 00 65 00 01 01"))) is null && Xiberia.DsBattery(Pad(65, Hex("00 55 12 01 00 00 55"))) is null
            && Xiberia.DsDongleStatusRequest()[..5].SequenceEqual(Hex("00 AA 14 00 00"))
            && Xiberia.DsPairedModel(Pad(65, Hex("00 55 14 05 00 01 F9 36 23 AA"))) == "XIBERIA X7 Pro Max"
            && Xiberia.DsPairedModel(Pad(65, Hex("00 55 14 05 00 01 F9 36 28 AA"))) == "XIBERIA Z7 Ultra Max"
            && Xiberia.DsPairedModel(Pad(65, Hex("00 55 14 05 00 00 F9 36 23 AA"))) == ""
            && Xiberia.DsPairedModel(Pad(65, Hex("00 55 14 05 00 01 F9 36 99 AA"))) == ""
            && Xiberia.DsPairedModel(Pad(65, Hex("00 55 14 05 FF 01 F9 36 23 AA"))) is null);
    }

    private static void DsMouseConverse(Action<string, bool> check)
    {
        var bat85 = Pad(65, Hex("00 55 12 1A 00 00 55 00 01 01"));
        var asleep = Pad(65, Hex("00 55 12 1A 00 00 32 00 01 00"));
        var echo = Xiberia.DsRequest();
        var noise = Pad(65, Hex("00 55 13 04 00 00 04 F9 36"));
        var idX7ProMax = Pad(65, Hex("00 55 14 05 00 01 F9 36 23 AA"));

        long t = 1000;
        var q1 = new Queue<byte[]?>([bat85]);
        var ex1 = new FakeExchange("x7-test-wired", _ => q1.Count > 0 ? q1.Dequeue() : null);
        var r1 = Xiberia.ReadDsMouse(ex1, shared: false, () => t);

        // Regression (b3ee8d1f): 2.4G retry without flush, skip echo/noise, 0x14 Identify + cache.
        var q2 = new Queue<byte[]?>([null, echo, noise, bat85, noise, idX7ProMax]);
        var ex2 = new FakeExchange("x7-test-shared-delayed", _ => { t += 10; return q2.Count > 0 ? q2.Dequeue() : null; });
        var r2 = Xiberia.ReadDsMouse(ex2, shared: true, () => t);
        var q2b = new Queue<byte[]?>([bat85]);
        var ex2b = new FakeExchange("x7-test-shared-delayed", _ => q2b.Count > 0 ? q2b.Dequeue() : null);
        var r2b = Xiberia.ReadDsMouse(ex2b, shared: true, () => t);
        check("XIBERIA Converse (b3ee8d1f): wired 1-write read, 2.4G retry skipping noise/echo, 0x14 Identify and cache",
            r1 == new BatteryRead(85) && ex1.Writes.Count == 1
            && r2 == (new BatteryRead(85) with { Model = "XIBERIA X7 Pro Max" }) && ex2.Writes.Count == 3
            && r2b == (new BatteryRead(85) with { Model = "XIBERIA X7 Pro Max" }) && ex2b.Writes.Count == 1);

        var q3 = new Queue<byte[]?>([bat85]);
        var ex3 = new FakeExchange("x7-test-id-fail", _ => q3.Count > 0 ? q3.Dequeue() : null,
            w => { if (w[2] == 0x14) throw new TimeoutException("0x14 timed out"); });
        var r3 = Xiberia.ReadDsMouse(ex3, shared: true, () => t);
        var q4 = new Queue<byte[]?>([asleep]);
        var ex4 = new FakeExchange("x7-test-asleep", _ => q4.Count > 0 ? q4.Dequeue() : null);
        var r4 = Xiberia.ReadDsMouse(ex4, shared: true, () => t);
        bool threw = false;
        var ex5 = new FakeExchange("x7-test-write-fail", _ => null, _ => throw new System.IO.IOException("gone"));
        try { Xiberia.ReadDsMouse(ex5, shared: true, () => t); } catch (System.IO.IOException) { threw = true; }
        var ex6 = new FakeExchange("x7-test-timeout", _ => { t += Xiberia.DsAttemptTimeoutMs; return null; });
        var r6 = Xiberia.ReadDsMouse(ex6, shared: true, () => t);
        check("XIBERIA Converse edge cases: 0x14 error preserves battery, asleep short-circuits, write failure aborts, timeout caps at DsAttempts",
            r3 == new BatteryRead(85) && ex3.Writes.Count == 2
            && r4 == new BatteryRead(null, Asleep: true) && ex4.Writes.Count == 1
            && threw && ex5.Writes.Count == 1 && r6 is null && ex6.Writes.Count == Xiberia.DsAttempts);
    }

    private static void ItonEx02AndHeadset(Action<string, bool> check)
    {
        var ex02Pro = Shape(0x36F9, 0xAA02, 0xFFA0, 2, input: 64, output: 64, outputIds: [0xA0]);
        var flat = Pad(33, Hex("A1 02 25 4E"));
        var tlvFf = Pad(64, Hex("A1 02 FF 02 04 04 00 01 00 02 02 11 04 F9 36 02 AA 02 25 01 50 02 26 01 01"));
        var tlvNoFf = Pad(64, Hex("A1 02 02 04 02 01 02 02 25 01 4B 02 26 01 01"));
        var thunderobotNoLen = Pad(64, Hex("A1 02 04 01 11 02 11 E3 01 9B 36 02 13 31 32 33 34 35 36 02 25 23 02 26 01"));
        check("XIBERIA iton/EX02: 0xFFA0/2 collection (incl. Undeclared), flat & length-prefixed TLV parsing, and lengthless/malformed rejection",
            BrandFamilies.Find(ex02Pro) is { Family.Brand: "XIBERIA mouse", Ways: [{ Name: "xiberia.iton-battery" }, { Name: "xiberia.ex02-info" }] } fam
            && fam.Family.DisplayName(ex02Pro) == "XIBERIA EX02 PRO"
            && BrandFamilies.Find(ex02Pro with { OutputIds = new HashSet<byte>(), InputIds = new HashSet<byte> { 0xA0 } }) is { Ways.Count: 2 }
            && BrandFamilies.Find(ex02Pro with { InputLength = 32 }) is null && BrandFamilies.Find(ex02Pro with { Vendor = 0x369B }) is not { Family.Brand: "XIBERIA mouse" }
            && Xiberia.ItonBatteryRequest()[..3].SequenceEqual(Hex("A0 02 25")) && Xiberia.Ex02InfoRequest()[..2].SequenceEqual(Hex("A0 02"))
            && Xiberia.ItonBattery(flat) == new BatteryRead(78) && Xiberia.ItonBattery(tlvFf) == new BatteryRead(80)
            && Xiberia.ItonBattery(thunderobotNoLen) is null && Xiberia.ItonBattery(Pad(64, Hex("A1 02 FF 02 25 01 50 02 25 01 50"))) is null
            && Xiberia.ItonBattery(Pad(64, Hex("A1 02 FF 02 25 01 50 00 01"))) is null && Xiberia.ItonBattery(Hex("A1 02 FF 02 25 02 50")) is null
            && Xiberia.Ex02InfoBattery(tlvFf) == new BatteryRead(80) && Xiberia.Ex02InfoBattery(tlvNoFf) == new BatteryRead(75)
            && Xiberia.Ex02InfoBattery(flat) is null && Xiberia.Ex02InfoBattery(thunderobotNoLen) is null);

        var headset = Shape(0x36F9, 0xF008, 0xFF90, 1, input: 64, output: 64, outputIds: [0x55]);
        var ways = new[] { Shape(0x36F9, 0xAA20, 0xFF0A, 1, input: 65, output: 65, outputIds: [0x00]), ex02Pro }
            .SelectMany(s => BrandFamilies.Find(s)!.Value.Ways).ToList();
        check("XIBERIA headset isolation, XIBERIA HUB stand-aside and mouse attempt/timeout limits",
            BrandFamilies.Find(headset) is { Family: { Brand: "XIBERIA" } hFam, Ways: [{ Name: "xiberia.battery" }] }
            && hFam.Kind(headset) == DeviceKind.Headphones && hFam.StandAsideFor.SequenceEqual(["XIBERIA HUB.exe"])
            && ways.Count == 3 && ways.All(w => w.Attempts is >= 1 and <= 2 && w.TimeoutMs <= 1000));
    }
}
