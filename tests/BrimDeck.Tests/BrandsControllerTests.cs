using BrimDeck.Core;

// Controller brand families (Flydigi, GameSir, 8BitDo, NVIDIA SHIELD) and XInput Xbox 360 wireless receiver.
static class BrandsControllerTests
{
    private static HidShape Shape(int vendor, int product, int page, int usage = 1, int iface = -1, int input = 64, int output = 64, byte[]? outputIds = null)
        => BrandFamilyTests.Shape(vendor, product, page, usage, iface, input, output, outputIds: outputIds);
    private static string[] Names((BrandFamily Family, IReadOnlyList<BrandWay> Ways)? found) => found is { } f ? [.. f.Ways.Select(way => way.Name)] : [];
    private static byte[] Frame(int length, params (int At, byte Value)[] bytes)
    {
        var frame = new byte[length];
        foreach (var (at, value) in bytes) frame[at] = value;
        return frame;
    }

    public static void Run(Action<string, bool> check)
    {
        Others(check);
        Flydigi(check);
        GameSir(check);
        EightBitDo(check);
        ShieldAndXInput(check);
    }

    // Safety guard: none of these collections overlaps an existing core reader.
    private static void Others(Action<string, bool> check)
    {
        (int Vendor, int Product, int Page, int Usage)[] taken =
            [(0x37D7, 0x2401, 0xFFA0, 1), (0x37D7, 0x2501, 0xFFA0, 1), (0x37D7, 0x2502, 0xFFA0, 1), (0x3537, 0x1098, 0xFF7A, 1), (0x3537, 0x1033, 0xFFF0, 0x40),
             (0x3537, 0x103D, 0xFFF0, 0x40), (0x2DC8, 0x6009, 0x01, 5), (0x2DC8, 0x6003, 0x01, 5), (0x0955, 0x7214, 0x01, 5)];
        check("Controller brands: no collection they take overlaps another reader",
            taken.All(t => Dongles.Find(t.Vendor, t.Product, t.Page, "", 0, -1, t.Usage, 64, 64) is null && Headsets.Find(t.Vendor, t.Product) is null
                && Corsair.Find(t.Vendor, t.Product) is null && Pushes.Find(t.Vendor, t.Product, t.Page, t.Usage, -1, 64) is null
                && t.Vendor != PlayStation.Vendor));
    }

    private static void Flydigi(Action<string, bool> check)
    {
        var apex5 = BrandFamilies.Find(Shape(0x37D7, 0x2501, 0xFFA0, 1, 2, 33, 33, [0x03]));
        var vader5 = BrandFamilies.Find(Shape(0x37D7, 0x2401, 0xA0FF, 1, 1, 33, 33, [0x00]));
        var apex6Way = BrandFamilies.Find(Shape(0x37D7, 0x2502, 0xFFA0, 1, input: 33, outputIds: [0x00]))!.Value.Ways[0];
        var apex5Way = apex5!.Value.Ways[0];
        static byte[] Info(byte battery, byte device = 130, byte id = 0x03) =>
            [id, .. Frame(31, (0, 0x5A), (1, 0xA5), (2, 0x01), (5, device), (6, 1), (11, battery), (15, 0x41), (16, 0x71))];

        // Regression (#191): CD2 dock excluded, Vader 4/5 Pro 1000/1000 placeholder guard, Apex 5/6 step scaling.
        check("Flydigi: brand-wide 0xFFA0:1 matching (excluding CD2 dock 6001 and standard/short collections), steps x20 and Apex 6 x10, and WGI placeholder guard (#191)",
            apex5 is { Family.Brand: "Flydigi" } && Names(apex5).SequenceEqual(["flydigi.info"])
            && apex5Way.Request.SequenceEqual(new byte[] { 0x03, 0x5A, 0xA5, 0x01, 0x02, 0x00 })
            && vader5 is { Family.Brand: "Flydigi" } && vader5.Value.Ways[0].Request.SequenceEqual(new byte[] { 0x00, 0x5A, 0xA5, 0x01, 0x02, 0x00 })
            && BrandFamilies.Find(Shape(0x37D7, 0x2601, 0xFFA0, 1, 1, 33, 33, [0x00])) is { Family.Brand: "Flydigi", Ways.Count: 1 }
            && BrandFamilies.Find(Shape(0x37D7, 0x6001, 0xFFA0, 1, 0, 65, 65, [0x00])) is null
            && BrandFamilies.Find(Shape(0x37D7, 0x2401, 0x01, 5, outputIds: [0x00])) is null
            && BrandFamilies.Find(Shape(0x37D7, 0x2501, 0xFFA0, 1, input: 33, outputIds: [0x05])) is { Ways.Count: 0 }
            && apex5Way.Parse(Info(0x03)) == new BatteryRead(60, Accuracy: BatteryAccuracy.Steps)
            && apex5Way.Parse(Info(0x12, id: 0x00)) == new BatteryRead(40, true, Accuracy: BatteryAccuracy.Steps)
            && apex5Way.Parse(Info(0x20, id: 0x04)) == new BatteryRead(100, true, Accuracy: BatteryAccuracy.Steps)
            && apex6Way.Parse(Info(0x07, 149, 0x00)) == new BatteryRead(70, Accuracy: BatteryAccuracy.Steps)
            && apex5Way.Parse(Info(0x06)) is null && apex5Way.Parse(Info(0x30)) is null
            && apex5Way.Parse(BrandFamilies.Frame(33, 0x03, 0x5A, 0xA5, 0x01, 0x02, 0x00)) is null
            && BrimDeck.Core.Flydigi.WindowsPlaceholder(0x37D7, 0x2401, null, 1000, 1000)
            && BrimDeck.Core.Flydigi.WindowsPlaceholder(0x045E, 0x028E, "Controller (Flydigi VADER4)", 1000, 1000)
            && !BrimDeck.Core.Flydigi.WindowsPlaceholder(0x045E, 0x028E, "Controller (XBOX 360 For Windows)", 1000, 1000)
            && !BrimDeck.Core.Flydigi.WindowsPlaceholder(0x37D7, 0x2401, null, 640, 1000)
            && BrimDeck.Core.Flydigi.ReadOverHid(0x37D7, 0x2401) && !BrimDeck.Core.Flydigi.ReadOverHid(0x37D7, 0x6001));
    }

    private static void GameSir(Action<string, bool> check)
    {
        var nova = BrandFamilies.Find(Shape(0x3537, 0x1098, 0xFF7A, 1, 2, 65, 65, [0x00]));
        var g7 = BrandFamilies.Find(Shape(0x3537, 0x1033, 0xFFF0, 0x40, 1, 64, 64, [0x0F]));
        var tarantula = BrandFamilies.Find(Shape(0x3537, 0x103D, 0xFFF0, 0x40, input: 64, outputIds: [0x0F]))!.Value.Ways[0];
        var readme = Frame(65, (1, 0x01), (2, 0xF4), (3, 0x96), (4, 0x50), (5, 0x03), (6, 0x25), (11, 0x28), (19, 0x49));
        var cable = (byte[])readme.Clone(); cable[19] = 0xFF;
        check("GameSir: status (0xFF7A) and heartbeat (0xFFF0:0x40, G7/Tarantula) collection guards and parsers",
            nova is { Family.Brand: "GameSir" } && Names(nova).SequenceEqual(["gamesir.status"])
            && g7 is { Family.Brand: "GameSir", Ways: [{ Name: "gamesir.heartbeat", Transport: WayTransport.OutputListen }] }
            && BrandFamilies.Find(Shape(0x3537, 0x1098, 0x01, 5, outputIds: [0x00])) is null
            && BrandFamilies.Find(Shape(0x3537, 0x1033, 0xFFF0, 0x40, outputIds: [0x01])) is { Ways.Count: 0 }
            && BrimDeck.Core.GameSir.Status(readme) == new BatteryRead(73) && BrimDeck.Core.GameSir.Status(cable) == new BatteryRead(null, true)
            && BrimDeck.Core.GameSir.Status(BrandFamilies.Frame(65, 0x00, 0x01, 0x01, 0x00)) is null
            && BrimDeck.Core.GameSir.Status(Frame(65, (19, 0x49))) is null && BrimDeck.Core.GameSir.Status(Frame(65, (1, 0x01), (19, 0x65))) is null
            && g7.Value.Ways[0].Parse(Frame(64, (0, 0x12), (35, 1), (36, 87))) == new BatteryRead(87, true)
            && tarantula.Parse(Frame(64, (0, 0x12), (27, 1), (28, 50))) == new BatteryRead(50, true)
            && g7.Value.Ways[0].Parse(Frame(64, (0, 0x12), (36, 255))) is null
            && g7.Value.Ways[0].Parse(BrandFamilies.Frame(64, 0x0F, 0xF2, 0x00)) is null);
    }

    private static void EightBitDo(Action<string, bool> check)
    {
        var pro3 = BrandFamilies.Find(Shape(0x2DC8, 0x6009, 0x01, 5, input: 64, outputIds: [0x00]));
        byte[] real = [0x04, 0x0F, 0x80, 0x7F, 0x7F, 0x80, 0, 0, 0, 0, 0, 0, 0x09, 0x60, 0x14, 0xD7, 0xFB, 0xF6, 0xFF, 0xAA, 0x0F, 0x09, 0, 0x05, 0, 0x10, 0, 0xD0, 0x8E, 0x75, 0x01, 0x66];
        check("8BitDo: listen-only gamepad/joystick matching (excluding keyboard/mouse/Ultimate 2C) and report 0x04 byte 14 parsing",
            pro3 is { Family.Brand: "8BitDo", Ways: [{ Name: "8bitdo.report", Transport: WayTransport.Listen, Request.Length: 0 }] }
            && Names(BrandFamilies.Find(Shape(0x2DC8, 0x6003, 0x01, 4, input: 64))).SequenceEqual(["8bitdo.report"])
            && BrandFamilies.Find(Shape(0x2DC8, 0x5200, 0x01, 6)) is null && BrandFamilies.Find(Shape(0x2DC8, 0x301B, 0x01, 5)) is null
            && BrandFamilies.Find(Shape(0x2DC8, 0x6000, 0x01, 5, input: 9)) is null
            && BrimDeck.Core.EightBitDo.Battery(real) == new BatteryRead(20)
            && BrimDeck.Core.EightBitDo.Battery([.. real[..14], 0x80 | 90]) == new BatteryRead(90, true)
            && BrimDeck.Core.EightBitDo.Battery([.. real[..14], 0x00]) is null && BrimDeck.Core.EightBitDo.Battery([.. real[..14], 0x80]) is null
            && BrimDeck.Core.EightBitDo.Battery([0x01, .. real[1..]]) is null && BrimDeck.Core.EightBitDo.Battery(real[..14]) is null);
    }

    private static void ShieldAndXInput(Action<string, bool> check)
    {
        var shield = BrandFamilies.Find(Shape(0x0955, 0x7214, 0x01, 5, input: 65, output: 33, outputIds: [0x04]));
        var legacy = BrandFamilies.Find(Shape(0x0955, 0x7210, 0x01, 5, input: 65, output: 33, outputIds: [0x04]));
        var reply = Frame(65, (0, 0x03), (1, 0x07), (14, 73));
        check("NVIDIA SHIELD (2015/2017) & XInput Xbox 360: collection guards, percent/step parsing and wired/empty states",
            shield is { Family.Brand: "NVIDIA", Ways: [{ Name: "shield.battery" }] }
            && shield.Value.Ways[0].Request.SequenceEqual(BrandFamilies.Frame(33, 0x04, 0x07, 0x00))
            && BrandFamilies.Find(Shape(0x0955, 0x7211, 0x01, 5, outputIds: [0x04])) is null
            && BrandFamilies.Find(Shape(0x0955, 0x7214, 0x01, 5, outputIds: [0x01])) is { Ways.Count: 0 }
            && legacy is { Ways: [var oldWay] } && oldWay.Parse([.. reply[..5], 3, .. reply[6..]]) == new BatteryRead(60, Accuracy: BatteryAccuracy.Steps)
            && BrimDeck.Core.NvidiaShield.Battery(reply) == new BatteryRead(73)
            && BrimDeck.Core.NvidiaShield.Battery([0x03, 0x07, 0x05, .. reply[3..]]) is null
            && BrimDeck.Core.NvidiaShield.Battery([.. reply[..14], 101]) is null
            && XInputBattery.Receiver360Slot(0, 0x0002) && !XInputBattery.Receiver360Slot(0, 0x0000) && !XInputBattery.Receiver360Slot(0x0B13, 0x0002)
            && XInputBattery.Battery(0x02, 0) == new BatteryRead(10, Accuracy: BatteryAccuracy.Steps)
            && XInputBattery.Battery(0x03, 1) == new BatteryRead(40, Accuracy: BatteryAccuracy.Steps)
            && XInputBattery.Battery(0x03, 2) == new BatteryRead(70, Accuracy: BatteryAccuracy.Steps)
            && XInputBattery.Battery(0x02, 3) == new BatteryRead(100, Accuracy: BatteryAccuracy.Steps)
            && XInputBattery.Battery(0x01, 3) == new BatteryRead(null, Charging: true) && XInputBattery.Battery(0xFF, 1) == new BatteryRead(null)
            && XInputBattery.Battery(0x03, 4) == new BatteryRead(null) && XInputBattery.Battery(0x00, 3) is null);
    }
}
