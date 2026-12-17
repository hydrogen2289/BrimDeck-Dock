using BrimDeck.Core;

// BrandFamilies global safety rules, BrandFamilyTests.Shape helper (shared by slice-3 tests), and core brand families:
// BETOP (incl. KP20 scrambled & 5191 exclusion), VGN V108/Beiying/13-receivers & V98Pro V3 (Bytech 916),
// LANGTU/LEOBOG/Shinetek/AULA Huafenda, and Machenike/VGN HUB.
static class BrandFamilyTests
{
    public static HidShape Shape(int vendor, int product, int page, int usage = 1, int iface = -1, int input = 64, int output = 64, int feature = 0,
        byte[]? outputIds = null, byte[]? featureIds = null, string name = "")
        => new(vendor, product, page, usage, iface, input, output, feature, (outputIds ?? []).ToHashSet(), (featureIds ?? []).ToHashSet(), name);

    public static void Run(Action<string, bool> check)
    {
        Rules(check);
        Betop(check);
        VgnKeyboards(check);
        LangtuLeobog(check);
        Machenike(check);
    }

    private static byte[] Bytes(string hex) => Convert.FromHexString(hex.Replace(" ", ""));
    private static byte[] Sum20(params byte[] head) { var f = new byte[20]; head.CopyTo(f, 0); f[19] = (byte)f.Take(19).Sum(b => b); return f; }

    // Safety invariant: unique brands, and no family claims a generic desktop (0x01) or consumer (0x0C) collection.
    private static void Rules(Action<string, bool> check)
    {
        var all = BrandFamilies.All;
        check("Brand families: discovered by attribute and each brand name is unique",
            all.Count > 0 && all.Any(f => f.Brand == "BETOP") && all.Select(f => f.Brand).Distinct().Count() == all.Count);
        int[] standard = [0x01, 0x0C];
        bool none = true;
        foreach (var family in all)
            foreach (var page in standard)
                for (int vendor = 0; vendor < 0x10000; vendor += 0x101)
                    if (family.Takes(Shape(vendor, 0x0001, page))) none = false;
        check("Brand families: none takes a generic desktop or consumer collection", none);
    }

    private static void Betop(Action<string, bool> check)
    {
        var receiver = Shape(0x20BC, 0x5987, 0x00FF, 3, 1, outputIds: [0x02]);
        var found = BrandFamilies.Find(receiver);
        check("BETOP: unlisted 20BC tries plain/scrambled/legacy; 20BC:5191 excluded; standard pages and missing report 0x02 rejected; 20DD requires registered PID or BETOP name",
            found is { Family.Brand: "BETOP" } && found.Value.Ways.Select(w => w.Name).SequenceEqual(["betop.status", "betop.status.scrambled", "betop.base.common"])
            && BrandFamilies.Find(receiver with { UsagePage = 0xFF00 }) is { Ways.Count: 3 }
            && BrandFamilies.Find(Shape(0x20BC, 0x5191, 0x00FF, 3, outputIds: [0x02])) is null
            && BrandFamilies.Find(Shape(0x20BC, 0x5192, 0x0001, 5, outputIds: [0x02])) is null
            && BrandFamilies.Find(Shape(0x20BC, 0x5192, 0x00FF, 1, outputIds: [0x02])) is null
            && BrandFamilies.Find(Shape(0x20BC, 0x5192, 0x00FF, 3, outputIds: [0x01])) is { Ways.Count: 0 }
            && BrandFamilies.Find(Shape(0x20DD, 0x5128, 0x00FF, 3, outputIds: [0x02])) is { Family.Brand: "BETOP", Ways.Count: 1 }
            && BrandFamilies.Find(Shape(0x20DD, 0x1234, 0x00FF, 3, outputIds: [0x02])) is null
            && BrandFamilies.Find(receiver with { Vendor = 0x20DD, Name = "BEITONG Gamepad" }) is { Ways.Count: 3 });

        // Regression (#348): KP20 scrambled (20BC:5128) + plain/both routing + inverse table.
        check("BETOP plain & scrambled (#348 KP20): routing, invertible scramble table, battery/charging parsing and invalid frames",
            BrandFamilies.Find(Shape(0x20BC, 0x5128, 0x00FF, 3, outputIds: [0x02]))!.Value.Ways.Select(w => w.Name).SequenceEqual(["betop.status.scrambled"])
            && BrandFamilies.Find(Shape(0x20BC, 0x5127, 0x00FF, 3, outputIds: [0x02]))!.Value.Ways.Select(w => w.Name).SequenceEqual(["betop.status.scrambled", "betop.status"])
            && BrandFamilies.Find(Shape(0x20BC, 0x515C, 0x00FF, 3, outputIds: [0x02]))!.Value.Ways.Select(w => w.Name).SequenceEqual(["betop.status"])
            && BrimDeck.Core.Betop.Request().SequenceEqual(new byte[] { 0x02, 0x15 })
            && BrimDeck.Core.Betop.Battery([0x02, 0x15, 0x64, 0x00, 0x51, 0x01, 0x01, 0x00]) == new BatteryRead(100, true)
            && BrimDeck.Core.Betop.Battery([0x02, 0x15, 0x5D, 0x00, 0x50]) == new BatteryRead(93)
            && BrimDeck.Core.Betop.Battery([0x02, 0x15, 0x00, 0x00, 0x50]) is null && BrimDeck.Core.Betop.Battery([0x02, 0x12, 0x40, 0x00, 0x50]) is null
            && Enumerable.Range(0, 256).All(v => BrimDeck.Core.Betop.Unscramble(BrimDeck.Core.Betop.Scramble((byte)v)) == v)
            && BrimDeck.Core.Betop.ScrambledRequest().SequenceEqual(new byte[] { 0x02, 0xAD })
            && BrimDeck.Core.Betop.ScrambledBattery([0x02, 0xAD, 0x2C, 0x08, 0x08]) == new BatteryRead(100)
            && BrimDeck.Core.Betop.ScrambledBattery([0x02, 0xAD, 0x6D, 0x08, 0x09]) == new BatteryRead(37, true)
            && BrimDeck.Core.Betop.ScrambledBattery([0x02, 0xAD, 0x6D, 0x08, 0xC9]) == new BatteryRead(37, true)
            && BrimDeck.Core.Betop.ScrambledBattery([0x02, 0xAD, 0x08, 0x08, 0x08]) is null
            && BrimDeck.Core.Betop.ScrambledBattery([0x02, 0x15, 0x64, 0x00, 0x50]) is null);

        BrandWay Read(int product) => BrandFamilies.Find(receiver with { Product = product })!.Value.Ways[0];
        var reply = Bytes("02 00 00 10 01 03 2A 48 00");
        var unknown = found!.Value.Ways[2];
        var zeus = receiver with { Product = 0x5073, Usage = 2, InputLength = 24, InputIds = new HashSet<byte> { 4 } };
        var status = new byte[24]; status[0] = 4; status[1] = 2; status[23] = 0x48;
        var shell = (byte[])status.Clone(); shell[23] = 0xC8;
        var unlinked = (byte[])status.Clone(); unlinked[23] = 0;
        var listen = BrandFamilies.Find(zeus)!.Value.Ways.Single();
        check("BETOP legacy, Pangu/Honghu and Zeus listen: offsets, ambiguity rejection and unlinked/shell guards",
            Read(0x501B).Request.SequenceEqual(Bytes("02 00 00 10")) && Read(0x501B).Parse(reply) == new BatteryRead(72)
            && Read(0x505C).Parse(reply) == new BatteryRead(42)
            && Read(0x507F).Request.SequenceEqual(Bytes("02 90 00 00 10")) && Read(0x507F).Parse(Bytes("02 90 00 00 10 01 03 2A 00")) == new BatteryRead(42)
            && unknown.Parse(reply) is null && unknown.Parse(Bytes("02 00 00 10 01 03 48 48 00")) == new BatteryRead(72)
            && unknown.Parse(Bytes("02 00 00 10 01 03 FE 48 00")) == new BatteryRead(72)
            && BrandFamilies.Find(receiver with { Product = 0x5162, UsagePage = 0xFF80, Usage = 1 })!.Value.Ways.Single().Parse(Bytes("02 15 48 00 01 04")) == new BatteryRead(72, true)
            && BrandFamilies.Find(receiver with { Product = 0x2104, UsagePage = 0xFF7A, Usage = 1 })!.Value.Ways.Single().Parse(Bytes("02 15 48 00 01 04")) == new BatteryRead(4)
            && listen.Transport == WayTransport.Listen && listen.Request.Length == 0
            && listen.Parse(status) == new BatteryRead(80, Accuracy: BatteryAccuracy.Steps)
            && listen.Parse(shell) is null && listen.Parse(unlinked) is null && BrandFamilies.Find(zeus with { Usage = 3 }) is null);
    }

    private static void VgnKeyboards(Action<string, bool> check)
    {
        // Regression (#278 V108, #190 258A:024F bit 0x10, VGN 13 receivers).
        var v108Shape = Shape(0x391D, 0x2A02, 0xFF02, 0x0002, 1, 25, 20, outputIds: [0x13]);
        var v98Rx = BrandFamilies.Find(Shape(0x258A, 0x024F, 0xFF02, 0x0002, -1, 20, 20, outputIds: [0x13]))!.Value.Ways.Single();
        var v87Rx = BrandFamilies.Find(Shape(0x258A, 0x027B, 0xFF02, 0x0002, -1, 20, 20, outputIds: [0x13]))!.Value.Ways.Single();
        check("VGN V108 (#278) & Beiying 0x13 receivers (#190): collection guards, checksum, and bit-0x10 vs high-nibble charging",
            BrimDeck.Core.VgnV108.Request().SequenceEqual(Bytes("13 4A 01 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 5E"))
            && BrimDeck.Core.VgnV108.Battery(Bytes("13 4A 01 00 02 64 01 00 00 00 00 00 00 00 00 00 00 00 00 C5")) == new BatteryRead(100)
            && BrimDeck.Core.VgnV108.Battery(Sum20(0x13, 0x4A, 0x01, 0x00, 0x02, 50, 0x20)) == new BatteryRead(50, true)
            && BrimDeck.Core.VgnV108.Bit10Battery(Sum20(0x13, 0x4A, 0x01, 0x00, 0x02, 50, 0x10)) == new BatteryRead(50, true)
            && BrimDeck.Core.VgnV108.Bit10Battery(Sum20(0x13, 0x4A, 0x01, 0x00, 0x02, 50, 0x20)) == new BatteryRead(50)
            && BrimDeck.Core.VgnV108.Battery(BrimDeck.Core.VgnV108.Request()) is null
            && BrandFamilies.Find(v108Shape) is { Family.Brand: "VGN V108", Ways.Count: 1 }
            && BrandFamilies.Find(v108Shape with { UsagePage = 0x0001, Usage = 0x0006 }) is null
            && BrandFamilies.Find(v108Shape with { OutputIds = new HashSet<byte> { 0x01 } }) is null
            && v98Rx.Parse(Sum20(0x13, 0x4A, 0x01, 0x00, 0x00, 99, 0x10)) == new BatteryRead(99, true)
            && v98Rx.Parse(Sum20(0x13, 0x4A, 0x01, 0x00, 0x02, 50, 0x20)) == new BatteryRead(50)
            && v98Rx.Parse(Sum20(0x13, 0x4A, 0x01, 0x00, 0x02, 0, 0x00)) == new BatteryRead(0)
            && v98Rx.Parse(Sum20(0x13, 0x4A, 0x01, 0x00, 0x02, 101, 0x00)) is null
            && v87Rx.Parse(Sum20(0x13, 0x4A, 0x01, 0x00, 0x02, 80, 0x20)) == new BatteryRead(80, true)
            && BrandFamilies.Find(Shape(0x391D, 0x2A01, 0xFF02, 2, -1, 20, 20, outputIds: [0x13])) is { Family.Brand: "VGN 13 receiver" });

        // VGN V98Pro V3 wired (Bytech 916 520-byte feature report 9).
        var req9 = Bytech916.Request(0x09);
        check("VGN V98Pro V3 wired (Bytech 916): 520B feature report 9, charging nibble, echo/bounds rejection and collection guard",
            req9.Length == 520 && req9[..8].SequenceEqual(Bytes("09 87 00 00 01 00 02 00"))
            && Bytech916.Battery(0x09, Bytes("09 87 00 00 01 00 02 00 64 11")) == new BatteryRead(100, true)
            && Bytech916.Battery(0x09, Bytes("09 87 00 00 01 00 02 00 64 01")) == new BatteryRead(100)
            && Bytech916.Battery(0x09, Bytes("09 87 00 00 01 00 02 00 00 11")) is null
            && Bytech916.Battery(0x09, Bytes("09 86 00 00 01 00 02 00 64 11")) is null && Bytech916.Battery(0x09, req9) is null
            && BrandFamilies.Find(Shape(0x258A, 0x024E, 0xFF02, 1, 1, feature: 520, featureIds: [0x09])) is { Family.Brand: "VGN keyboard", Ways.Count: 1 }
            && BrandFamilies.Find(Shape(0x258A, 0x024E, 0x02FF, 0x0100, 1, feature: 520, featureIds: [0x09])) is { Family.Brand: "VGN keyboard" }
            && BrandFamilies.Find(Shape(0x258A, 0x024E, 0xFF02, 1, 1, feature: 519, featureIds: [0x09])) is null
            && BrandFamilies.Find(Shape(0x258A, 0x024E, 0x0001, 1, 1, feature: 520, featureIds: [0x09])) is null);
    }

    private static void LangtuLeobog(Action<string, bool> check)
    {
        // Regression (#349): Shinetek keyboards & Machenike mice on 1A2C, 3554:FA09 LEOBOG/LANGTU, and Huafenda (LANGTU & AULA 38A6/FEFC).
        HidShape Shinetek(int product, int page = 0xFF02, int usage = 2, int length = 65) => Shape(0x1A2C, product, page, usage, 0, length, length, outputIds: [0x00]);
        var rx = BrandFamilies.Find(Shinetek(0x8FFF))!.Value;
        check("Shinetek (#349): keyboard cables, Machenike mice cables and dual-way 8FFF receiver, plus keyboard/mouse parsers",
            BrandFamilies.Find(Shinetek(0xA047)) is { Family.Brand: "Shinetek", Ways: [{ Name: "shinetek.status", ProbeOnAsleep: false }] } t98
            && t98.Family.DisplayName(Shinetek(0xA047)) == "LANGTU T98 RGB" && t98.Family.DisplayName(Shinetek(0x8FFF)) is null
            && BrandFamilies.Find(Shinetek(0xAFFF)) is null && BrandFamilies.Find(Shinetek(0xA047, length: 33)) is null
            && BrandFamilies.Find(Shinetek(0x9015)) is { Ways: [{ Name: "shinetek.mouse" }] } m7 && m7.Family.DisplayName(Shinetek(0x9015)) == "Machenike M7 Pro"
            && rx.Ways.Select(w => w.Name).SequenceEqual(["shinetek.status", "shinetek.mouse"])
            && rx.Ways[0].ProbeOnAsleep && !rx.Ways[1].ProbeOnAsleep && rx.Family.WayKind("shinetek.mouse") == DeviceKind.Mouse
            && BrimDeck.Core.Shinetek.Battery([0xAA, 0x55, 0xCC, 0x33, 0x0E, 0x64, 0x03, 0x00], false) == new BatteryRead(100, true)
            && BrimDeck.Core.Shinetek.Battery([0xAA, 0x55, 0xCC, 0x33, 0x0E, 0x2A, 0x02], true) == new BatteryRead(42)
            && BrimDeck.Core.Shinetek.Battery([0xAA, 0x55, 0xCC, 0x33, 0x0E, 0x00, 0x00], true) == new BatteryRead(null, Asleep: true)
            && BrimDeck.Core.Shinetek.Battery([0xAA, 0x55, 0xCC, 0x33, 0x0E, 0x00, 0x00], false) is null
            && BrimDeck.Core.Shinetek.MouseBattery([0xAA, 0x55, 0xCC, 0x33, 0xFD, 0x50, 0x02, 0x00], true) == new BatteryRead(80)
            && BrimDeck.Core.Shinetek.MouseBattery([0xAA, 0x55, 0xCC, 0x33, 0x0E, 0x64, 0x02], true) is null
            && BrimDeck.Core.Shinetek.MouseBattery([0xAA, 0x55, 0xCC, 0x33, 0xFD, 0x00, 0x00], true) == new BatteryRead(null, Asleep: true));

        HidShape Sonix(int product, int page = 0xFF68) => Shape(0x0C45, product, page, 0x61, 2, 65, 65, outputIds: [0x00]);
        var aula = Shape(0x38A6, 0x2711, 0xFF68, 0x61, 2, 33, 33, outputIds: [0x00], name: "AULA F87ProV2D");
        var fefc = Shape(0x0C45, 0xFEFC, 0xFF68, 0x61, 1, 33, 33, outputIds: [0x00], name: "AULA NOVA87 Dongle");
        var huafenda = BrandFamilies.Find(aula)!.Value;
        check("FA09 & Huafenda (LANGTU / AULA 38A6 / FEFC): model code uniqueness, 33B/65B requests, boot exclusion and naming",
            Dongles.AulaModel(Sum20(0x13, 0x05, 0x01, 0x00, 0x0A, 0x03, 0x00, 0x00, 0x00, 0x00, 0xA2)) == "LEOBOG Hi75"
            && Dongles.AulaModel(Sum20(0x13, 0x05, 0x01, 0x00, 0x0A, 0x03, 0x00, 0x00, 0x00, 0x01, 0xAD)) == "LANGTU L18"
            && Dongles.AulaModels.Select(m => Convert.ToHexString(m.Code)).Distinct().Count() == Dongles.AulaModels.Length
            && BrandFamilies.Find(Sonix(0x8008)) is { Family.Brand: "Huafenda keyboard" }
            && BrandFamilies.Find(Sonix(0x8008, 0xFF60)) is null
            && huafenda.Family.Brand == "Huafenda keyboard" && huafenda.Ways[0].Request.SequenceEqual(SonixQuery.HuafendaRequest(33))
            && BrandFamilies.Find(aula with { InputLength = 65, OutputLength = 65 })!.Value.Ways[0].Request.SequenceEqual(SonixQuery.HuafendaRequest(65))
            && BrandFamilies.Find(aula with { Name = "AULA Boot" }) is null && BrandFamilies.Find(aula with { UsagePage = 0xFFB0 }) is null
            && BrandFamilies.Find(fefc) is { Family.Brand: "Huafenda keyboard" }
            && BrandFamilies.Find(fefc with { Name = "AJAZZ 2.4G" }) is null
            && BrandFamilies.Find(fefc with { UsagePage = 0xFF60, Interface = 3, Name = "AJAZZ 2.4G" }) is { Family.Brand: "Huafenda keyboard" }
            && huafenda.Family.DisplayName(aula with { Name = "MINI 68 HE PRO" }) == "AULA MINI 68 HE PRO"
            && huafenda.Family.DisplayName(fefc) == "AULA NOVA87" && huafenda.Family.DisplayName(aula with { Name = "" }) == "AULA Keyboard");
    }

    private static void Machenike(Action<string, bool> check)
    {
        HidShape Telink(int product, int page) => Shape(0x248A, product, page, 1, 1, 21, 21, 21, featureIds: [0x51]);
        var g7 = Shape(0x320F, 0x22A4, 0xFF1C, 0x92, -1, 64, 64, outputIds: [0x04]);
        var g7Ans = new byte[64]; g7Ans[0] = 0x04; g7Ans[3] = 0x1A; g7Ans[8] = 57; g7Ans[9] = 1;
        var l7Mix8K = Shape(0x0BDA, 0xFFE6, 0xFFC1, 1, 1, 64, 64, outputIds: [0xB3]);
        var hub = Shape(0x089D, 0x062F, 0xFF01, 0x10, -1, 33, 33, outputIds: [0x00]);
        var info10 = new byte[32]; info10[0] = 0x10; "M603"u8.ToArray().CopyTo(info10, 4); info10[12] = 1; info10[13] = 64; info10[14] = 1;
        var off = (byte[])info10.Clone(); off[14] = 0;
        var nearlink = Shape(0x369B, 0x0043, 0xFFA0, 2, -1, 64, 64, outputIds: [0xA0]);
        check("Machenike & VGN HUB B3: Telink identity/bond, G7, L7 Mix 8K, VGN B3 cables, EWEADN 0x10, Beiyin, NearLink and Compx",
            BrandFamilies.Find(Telink(0xFF4C, 0x008C)) is { Family.Brand: "Machenike mouse", Ways: [{ Name: "machenike.identity", Before.Count: 1 }] } f
            && f.Family.DisplayName(Telink(0xFF4C, 0x008C)) == "Machenike L7 Mix"
            && BrandFamilies.Find(Telink(0xFFE1, 0xFF01)) is { Ways: [{ Before.Count: 0 }] }
            && BrandFamilies.Find(Telink(0xFF4C, 0xFF01)) is null
            && BrandFamilies.Find(g7) is { Ways: [{ Name: "machenike.g7" }] } && MachenikeMice.G7Battery(g7Ans) == new BatteryRead(57)
            && MachenikeMice.G7Battery(Dongles.VgnRequest()) is null && BrandFamilies.Find(g7 with { Product = 0x226F }) is null
            && BrandFamilies.Find(l7Mix8K) is { Family.Brand: "Machenike 8K mouse", Ways: [{ Name: "machenike.status" }] }
            && BrandFamilies.Find(l7Mix8K with { Product = 0xFFD4, Interface = 2 }) is { Ways.Count: 1 }
            && BrandFamilies.Find(l7Mix8K with { Product = 0xFFD4, Interface = 1 }) is null
            && BrandFamilies.Find(l7Mix8K with { Vendor = 0x391D, Product = 0x1023, Interface = 2 }) is { Ways: [{ Name: "vgn.b3" }] }
            && BrandFamilies.Find(hub)!.Value.Ways.Select(w => w.Name).SequenceEqual(["eweadn.info", "eweadn.info10"])
            && EweadnMice.Info10(info10) == new BatteryRead(64, true) && EweadnMice.Info10(off) == new BatteryRead(null, Asleep: true)
            && EweadnMice.CableInfo10(off) == new BatteryRead(64, true) && EweadnMice.Info(info10) is null
            && BrandFamilies.Find(Shape(0x372E, 0x101F, 0xFF00, 1, -1, 0, 0, 64, featureIds: [0x03])) is { Ways: [{ Name: "eweadn.beiyin" }] }
            && BrandFamilies.Find(nearlink) is { Family.Brand: "NearLink receiver" } n && n.Family.Kind(nearlink) == DeviceKind.Mouse && n.Family.Kind(nearlink with { Product = 0x0999 }) is null
            && Dongles.IsCompxOfficial(0x3554, 0xF54D));
    }
}
