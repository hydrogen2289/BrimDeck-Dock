using BrimDeck.Core;
using static BrandFamilyTests;

// Mouse brand families: attempt/timeout limits, non-overlap guard, Glorious/Vancer, Keychron/VGN B3, Darmoshark,
// EWEADN (Info/Beiyin #315), AULA (SC380/L9/38A6 brand-wide/Identify/Vision/V9Pro+/Neos75), Thunderobot/Metapanda/NearLink,
// HyperX, Finalmouse, Incott, Ryunix (+ EWEADN X23 Pro), Redragon, Scyrox, Pulsar, HECATE G3M PRO, VGN Dragonfly3 SE,
// LINGBAO M1 Pro, and ATK Nearlink/HECHI.
static class BrandsMouseTests
{
    private static readonly List<BrandWay> Seen = [];

    private static IReadOnlyList<string>? Ways(HidShape shape, string brand)
    {
        if (BrandFamilies.Find(shape) is not { } found || found.Family.Brand != brand) return null;
        Seen.AddRange(found.Ways);
        return [.. found.Ways.Select(way => way.Name)];
    }
    private static bool Named(HidShape shape, string brand, params string[] names) => Ways(shape, brand) is { } ways && ways.SequenceEqual(names);
    private static bool Untaken(HidShape shape) => BrandFamilies.Find(shape) is null;
    private static BrandWay Way(HidShape shape, string name) => BrandFamilies.Find(shape)!.Value.Ways.Single(way => way.Name == name);
    private static byte[] Pad(int length, params byte[] head) => BrandFamilies.Frame(length, head);
    private static byte[] Hex(string text) => Convert.FromHexString(text.Replace(" ", ""));

    public static void Run(Action<string, bool> check)
    {
        Seen.Clear();
        GloriousVancerAndKeychron(check);
        DarmosharkAndEweadn(check);
        Aula(check);
        ThunderobotAndMetapanda(check);
        HyperXAndFinalmouse(check);
        IncottRyunixRedragon(check);
        ScyroxPulsarAndMore(check);
        Others(check);
        // Safety guard: attempt and timeout limits across mouse families (exception: EWEADN X23 Pro passive listen).
        check("Mouse families: every read stays within attempt/timeout limits (1-2 attempts, <=1000 ms, listen <=600 ms / X23 1200 ms)",
            Seen.Count > 0 && Seen.All(way => way.Attempts is >= 1 and <= 2
                && way.TimeoutMs <= (way.Transport == WayTransport.Listen ? way.Name == "ryunix.x23" ? RyunixMice.X23ListenMs : 600 : 1000)));
    }

    private static void GloriousVancerAndKeychron(Action<string, bool> check)
    {
        var gl = Shape(0x258A, 0x2022, 0xFFFF, 0, 0, 0, 0, 65, featureIds: [0x00]);
        var kc = Shape(0x3434, 0xD028, 0xFFC1, 1, 4, outputIds: [0xB3]);
        var reply = Pad(64, 0xB4, 0x06); reply[20] = 0x55;
        var charging = Pad(64, 0xB4, 0x06); charging[20] = 0xD5;
        check("Glorious, Vancer & Keychron platform (Jingzao/RIDLAG/Motospeed/VGN B3): matching, exclusions and battery/charging parsing",
            Named(gl, "Glorious", "glorious.f83") && Untaken(Shape(0x258A, 0x2011, 0xFFA0, 1, feature: 65, featureIds: [0x00]))
            && MouseShapes.Battery83(Pad(65, 0x00, 0xA1, 0, 0, 0, 0, 0x83, 0x01, 0x4B)) == new BatteryRead(75, true)
            && MouseShapes.Battery83(Pad(65, 0x00, 0xA4, 0, 0, 0, 0, 0x83, 0x00, 0x50)) == new BatteryRead(null, Asleep: true)
            && MouseShapes.Battery83(MouseShapes.Request83()) is null
            && Named(Shape(0x373E, 0x0067, 0xFFFF, 0, feature: 65, featureIds: [0x00]), "Vancer", "vancer.f83")
            && Untaken(Shape(0x373E, 0x001E, 0xFFFF, 0, 2, feature: 65, featureIds: [0x00]))
            && Named(kc, "Keychron mouse", "keychron.status")
            && Named(Shape(0x3434, 0xD060, 0xC1FF, 0x0100, outputIds: [0xB3], featureIds: [0xB3]), "Keychron mouse", "keychron.status", "keychron.status-feature")
            && Untaken(Shape(0x3434, 0xD077, 0xFFC1, 1, outputIds: [0xB3])) && Untaken(Shape(0x0BDA, 0xFFF1, 0xFFC1, 1, outputIds: [0xB3]))
            && Named(Shape(0x362D, 0xD107, 0x008C, 1, outputIds: [0xB3]), "JD Jingzao mouse", "jingzao.status")
            && Named(Shape(0x391D, 0x1A22, 0xFFC1, 1, outputIds: [0xB3]), "VGN mouse", "vgn.b3")
            && KeychronMice.Battery(reply) == new BatteryRead(85) && KeychronMice.Battery(charging) == new BatteryRead(85, true)
            && KeychronMice.Battery(Pad(64, 0xB3, 0x06)) is null && KeychronMice.Battery(Pad(64, 0xB4, 0x06)) is null);
    }

    private static void DarmosharkAndEweadn(Action<string, bool> check)
    {
        var dmRx = Shape(0x248A, 0xFF30, 0x008C, 1, 1, 33, 33, 1001, [0xB2], [0x51, 0x52]);
        var dmWay = Way(dmRx, "darmoshark.identity");
        var dmCable = Way(Shape(0x248A, 0xFF12, 0x008C, 1, 2, feature: 1001, featureIds: [0x51]), "darmoshark.identity");
        var m3s = Shape(0x1915, 0x0723, 0xFF0A, 1, input: 65, output: 65, outputIds: [0x00]);
        var ewHub = Shape(0x089D, 0x062F, 0xFF01, 0x10, input: 33, output: 33, outputIds: [0x00]);
        var ewCable = Way(Shape(0x088D, 0x062E, 0xFF01, 0x10, input: 33, output: 33, outputIds: [0x00]), "eweadn.info");
        var beiyin = Shape(0x372E, 0x1026, 0xFF00, 1, 0, 0, 0, 64, featureIds: [0x03]);
        // Regression (#315): Beiyin S9 PRO 8K accepts [4] == 0x00 as well as 0x02.
        check("Darmoshark (Telink identity + Nordic power) & EWEADN (Info/Cable/Beiyin #315)",
            Named(dmRx, "Darmoshark", "darmoshark.identity") && dmWay.Before.Count == 1
            && dmWay.Parse(Pad(21, Hex("51 03 01 8A 24 10 FF 00"))) == new BatteryRead(null, Asleep: true)
            && dmCable.Parse(Pad(21, Hex("51 03 01 8A 24 10 FF 00"))) is null
            && DarmosharkMice.Identity(Pad(21, Hex("51 06 01 00 8A 24 12 FF 09 02 00 4B 01"))) == new BatteryRead(75, true)
            && DarmosharkMice.Identity(DarmosharkMice.IdentityRequest()) is null
            && Named(m3s, "Darmoshark", "darmoshark.power") && Untaken(Shape(0x1915, 0xAE1C, 0xFFA0, 1, feature: 32))
            && DarmosharkMice.Power(Pad(64, 0x41, 0x00, 0x81, 0x01, 0x00, 0x02, 0x55, 0x01)) == new BatteryRead(85)
            && DarmosharkMice.Power(Pad(64, 0x41, 0x00, 0x81, 0x01, 0x00, 0x08, 0x15, 0x19, 0, 0, 0, 0x50)) == new BatteryRead(80)
            && Named(ewHub, "EWEADN mouse", "eweadn.info", "eweadn.info10")
            && EweadnMice.Info(Pad(32, Hex("30 00 01 0B 4D 31 33 37 01 22 95 AA 01 52 01"))) == new BatteryRead(82, true)
            && EweadnMice.Info(Pad(32, 0x30, 0x02)) == new BatteryRead(null, Asleep: true)
            && ewCable.Parse(Pad(32, Hex("30 00 01 0B 4D 31 35 36 01 22 95 AA 00 46 01"))) == new BatteryRead(70, true)
            && Named(beiyin, "EWEADN mouse", "eweadn.beiyin") && Named(beiyin with { Product = 0x108D }, "EWEADN mouse", "eweadn.beiyin")
            && EweadnMice.Beiyin(Pad(64, Hex("03 50 00 0B 02 01 49"))) == new BatteryRead(73)
            && EweadnMice.Beiyin(Pad(64, Hex("03 50 00 0B 00 01 C9"))) == new BatteryRead(73, true)
            && EweadnMice.Beiyin(Pad(64, Hex("03 50 00 0B 01 01 49"))) is null && EweadnMice.Beiyin(EweadnMice.BeiyinRequest()) is null);
    }

    private static void Aula(Action<string, bool> check)
    {
        var sc380 = Shape(0x258A, 0x0138, 0xFF02, 2, 0, 0, 0, 520, featureIds: [0x09]);
        var x5Rx = Shape(0x38A6, 0x28F9, 0xFFA8, 2, input: 64, output: 64, outputIds: [0x0B], name: "AULA Receiver");
        var x5Cable = Shape(0x38A6, 0x2F08, 0xFFA8, 2, input: 64, output: 64, outputIds: [0x0B], name: "AULA-X5 Ultra");
        var l9Chg = Pad(32, 0x0A, 0x81); l9Chg[17] = 1; l9Chg[18] = 0x40;
        var wch = Shape(0x1A86, 0x00BB, 0xFFA8, 2, input: 64, output: 64, outputIds: [0x0B], name: "6011 Receiver");
        // Safety guard: AULA boot/update PIDs & Bootloader names are never asked and never overlap Models.
        check("AULA SC380 & 38A6 brand-wide mice: boot-ID exclusions, 0xA0 mouse identify, WCH name guard and Twins",
            Named(sc380, "AULA mouse", "aula.sc380") && AulaMice.Sc380(Pad(520, Hex("09 0C 09 01 01 00 01 00 4E"))) == new BatteryRead(78)
            && AulaMice.Sc380(Pad(520, AulaMice.Sc380Request())) is null
            && Named(x5Rx, "AULA mouse", "aula.l9") && Named(x5Cable, "AULA mouse", "aula.l9")
            && Untaken(x5Cable with { Product = 0x2F09 }) && Untaken(x5Rx with { Product = 0x28FA }) && Untaken(x5Rx with { Product = 0x28ED })
            && Untaken(x5Cable with { Product = 0x2F40, Name = "AULA Bootloader" }) && Untaken(Shape(0x38A6, 0x0030, 0xFFAB, 1))
            && Way(x5Rx, "aula.l9").Identify!.SequenceEqual(new byte[] { 0x0B, 0xA0, 0x00 }) && Way(x5Cable, "aula.l9").Identify is null
            && AulaMice.L9(l9Chg) == new BatteryRead(64, true) && AulaMice.L9(Pad(32, 0x0B, 0x81)) is null
            && AulaMice.MouseModel(Pad(32, 0x0A, 0xA0, 0x00, 0x00, 0xA6, 0x38, 0x08, 0x2F)) == "AULA X5 Ultra"
            && AulaMice.MouseModel(Pad(32, 0x0A, 0xA0, 0x00, 0x00, 0xA6, 0x38, 0x40, 0x2F)) == ""
            && AulaMice.MouseModel(Pad(32, 0x0A, 0xA0, 0x00, 0x01, 0xA6, 0x38, 0x08, 0x2F)) is null
            && Named(wch, "AULA mouse", "aula.l9") && Untaken(wch with { Name = "USB Receiver" })
            && Dongles.Twins.Contains(("38A6:28F9", "38A6:2F08"))
            && !AulaMice.Models.Any(m => AulaMice.BootIds.Contains(m.Cable) || AulaMice.BootIds.Contains(m.Receiver)));

        var v9 = Shape(0x320F, 0x22BA, 0xFF1C, 0x92, 1, 64, 64, outputIds: [0x04], name: "AULA-V9Pro+");
        var neos = Shape(0x6D66, 0x8572, 0xFF60, 0x61, input: 33, output: 33, outputIds: [0x00], name: "AULA-Neos75 dongle");
        check("AULA V9Pro+, Vision (22BA/22A0/22B6-B8) and Neos75 (CRC-16/CCITT-FALSE & 1EA7 name guard)",
            Named(v9, "AULA V9Pro+", "aula.v9proplus") && Report04Status.Aula(Pad(64, 0x04, 0, 0, 0x1A, 0, 0, 0, 0, 82, 1)) == new BatteryRead(82, true)
            && Report04Status.Aula(Report04Status.AulaRequest()) is null
            && Named(v9 with { Name = "AULA-X9Pro" }, "AULA vision mouse", "aula.vision")
            && Way(v9 with { Product = 0x22B6, Name = "AULA-V9Ultra" }, "aula.vision").Request.SequenceEqual(Report04Status.VisionRequest(true))
            && Untaken(v9 with { Name = "VGN F1" })
            && Report04Status.Vision(Pad(64, 0x04, 0, 0, 0x1A, 0x38, 0, 0, 0, 0x4B, 0x01)) == new BatteryRead(75, true)
            && Report04Status.Vision(Pad(64, 0x04, 0, 0, 0x1A, 0x38, 0, 0, 0, 0x00, 0x00)) is null
            && Named(neos, "AULA Neos75", "aula.neos75") && Named(neos with { Vendor = 0x1EA7, Product = 0x4884, Name = "AULA-Neos75" }, "AULA Neos75", "aula.neos75")
            && Untaken(neos with { Vendor = 0x1EA7, Product = 0x4884, Name = "USB Keyboard" }) && Untaken(neos with { Name = "USB Keyboard" })
            && AulaMice.Crc16("123456789"u8) == 0x29B1 && AulaMice.Neos75Request().SequenceEqual(Pad(33, 0x00, 0x51, 0x16, 0, 0, 0, 0, 0xB5, 0x38))
            && AulaMice.Neos75(Pad(32, 0x51, 0x16, 0x00, 0, 0, 0x01, 0, 0, 0x50, 0x01)) == new BatteryRead(80, true)
            && AulaMice.Neos75(Pad(32, 0x51, 0x16, 0x00, 0, 0, 0x00, 0, 0, 0x50)) is null);
    }

    private static void ThunderobotAndMetapanda(Action<string, bool> check)
    {
        var ml903 = Shape(0x369B, 0x0234, 0xFFA0, 2, input: 64, output: 64, outputIds: [0xA0]);
        var mlMeasured = Pad(64, Hex("A1 02 04 01 11 02 11 E3 01 9B 36 02 13 31 32 33 34 35 36 02 25 23 02 26 01"));
        var mlTail = (byte[])mlMeasured.Clone(); mlTail[40] = 1;
        var p1 = Shape(0x369B, 0x00B3, 0xFFA0, 2, input: 64, output: 64, outputIds: [0xA0]);
        var other = Shape(0x369B, 0x0235, 0xFFA0, 2, input: 64, output: 64, outputIds: [0xA0]);
        var mpMeasured = Pad(64, Hex("A1 50 01 03 0D 02 04 25 1F 44 03 03 02 06 04 00 01 1B"));
        byte[] WithLevel(byte v) { var f = (byte[])mpMeasured.Clone(); f[8] = v; return f; }
        var off = Pad(64, 0xA1, 0x50);
        // Regression (#305): Metapanda P1 + generic NearLink 0x369B fallback + Thunderobot ML903.
        check("Thunderobot ML903 & Metapanda P1 (#305) / NearLink 0x369B: TLV parsing, asleep vs generic null, and malformed rejection",
            Named(ml903, "Thunderobot", "thunderobot.info") && ThunderobotMice.Battery(mlMeasured) == new BatteryRead(35)
            && ThunderobotMice.Battery(mlTail) is null && ThunderobotMice.Battery(Pad(64, 0xA0, 0x02)) is null
            && Named(p1, "Metapanda", "metapanda.status") && Named(other, "NearLink receiver", "metapanda.status", "thunderobot.info")
            && MetapandaMice.Status(mpMeasured) == new BatteryRead(31)
            && MetapandaMice.Status(WithLevel(188)) == new BatteryRead(null, Charging: true)
            && MetapandaMice.Status(WithLevel(189)) == new BatteryRead(100)
            && Way(p1, "metapanda.status").Parse(off) == new BatteryRead(null, Asleep: true)
            && Way(other, "metapanda.status").Parse(off) is null
            && MetapandaMice.Status(WithLevel(0)) is null && MetapandaMice.Status(WithLevel(101)) is null
            && MetapandaMice.StatusOrAsleep(Pad(64, 0xA0, 0x50)) is null && MetapandaMice.StatusOrAsleep([]) is null);
    }

    private static void HyperXAndFinalmouse(Action<string, bool> check)
    {
        var haste = Shape(0x03F0, 0x028E, 0xFF00, 1, input: 65, output: 65, outputIds: [0x00]);
        var haste2 = Shape(0x03F0, 0x0D97, 0xFF00, 1, 2, 64, 64, outputIds: [0x50, 0x52]);
        var fm = Shape(0x361D, 0x0100, 0xFF00, 1, input: 64, output: 64, outputIds: [0x04]);
        check("HyperX mice (Haste/Dart/Haste 2, headsets excluded) & Finalmouse (status + voltage curve, cable excluded)",
            Named(haste, "HyperX mouse", "hyperx.heartbeat") && Named(haste2, "HyperX mouse", "hyperx.battery")
            && Untaken(Shape(0x0951, 0x16C4, 0xFF00, 1, input: 65, output: 65, outputIds: [0x00]))
            && Way(haste, "hyperx.heartbeat").Gated!(Pad(64, Hex("46 00 00 01 01"))) == true
            && Way(haste, "hyperx.heartbeat").Gated!(Pad(64, Hex("46 00 00 01 00"))) == false
            && HyperXMice.HeartbeatBattery(Pad(64, Hex("51 00 00 03 62 01 0F 66 10 00 40"))) == new BatteryRead(98, true)
            && HyperXMice.HeartbeatBattery(Pad(64, 0x51)) is null
            && Way(haste2, "hyperx.battery").Gate!.SequenceEqual(new byte[] { 0x52, 0x01 })
            && HyperXMice.Battery2Battery(Pad(64, 0x51, 0x02, 0x50, 0x01)) == new BatteryRead(80, true)
            && HyperXMice.Battery2Battery(Pad(64, 0x50, 0x02)) is null
            && Named(fm, "Finalmouse", "finalmouse.status", "finalmouse.voltage")
            && Untaken(Shape(0x361D, 0x0102, 0xFF00, 1, input: 64, output: 64, outputIds: [0x04]))
            && FinalmouseMice.Percent(4380) == 100 && FinalmouseMice.Percent(3880) == 50 && FinalmouseMice.Percent(0) is null
            && FinalmouseMice.Voltage(Pad(64, 0x05, 0x04, 0x05, 0x02, 0x64, 0x10)) == new BatteryRead(78, Accuracy: BatteryAccuracy.Voltage)
            && FinalmouseMice.Status(Pad(64, 0x05, 0x05, 0x26, 0x03, 0x50, 0x2C, 0x10)) == new BatteryRead(80)
            && FinalmouseMice.Voltage(Pad(64, 0x05, 0x04, 0x05, 0x02, 0x5C, 0x12)) is null);
    }

    private static void IncottRyunixRedragon(Action<string, bool> check)
    {
        var incott = Shape(0x093A, 0x522C, 0xFF05, 1, 3, input: 9);
        var x23 = Shape(0x04F3, 0x026F, 0x000A, 0x00, 1, 32, 0, name: "X23 Pro Receiver") with { InputIds = new HashSet<byte> { 0x04 } };
        var rdRx = Shape(0x258A, 0x002F, 0xFF00, 1, 1, 8, 0, 520, featureIds: [0x05, 0x08]);
        var rdCable = rdRx with { Product = 0x002E };
        check("Incott, Ryunix (+ EWEADN X23 Pro 1200ms listen) and Redragon M690 PRO (Machenike name preservation)",
            Named(incott, "Incott", "incott.listen") && Untaken(Shape(0x093A, 0x2510, 0xFF05, 1, input: 9))
            && IncottMice.Battery(Hex("09 5F 10 04 00 0F 0F 10")) == new BatteryRead(95)
            && IncottMice.Battery(Hex("09 E1 10 04 00 0F 0F 10")) == new BatteryRead(97, true)
            && IncottMice.Battery(Pad(33, Hex("09 5F 10 04 00 0F 0F 10 01"))) is null
            && Named(Shape(0x04F3, 0x026F, 0x000A, 0xC7, input: 10), "Ryunix", "ryunix.listen")
            && RyunixMice.Battery(Hex("04 01 02 04 54 01 02")) == new BatteryRead(84, true)
            && RyunixMice.Battery(Hex("04 00 02 01 37 00 00 00 01 20")) == new BatteryRead(null, Asleep: true)
            && Named(x23, "Ryunix", "ryunix.x23") && Way(x23, "ryunix.x23") is { Transport: WayTransport.Listen, TimeoutMs: 1200, Attempts: 1 }
            && Way(x23, "ryunix.x23").Parse(Hex("04 01 02 04 54 01 02")) == new BatteryRead(84, true)
            && Named(rdRx, "Redragon mouse", "redragon.m690") && Way(rdRx, "redragon.m690").Gate!.SequenceEqual(Pad(8, 0x05, 0x80))
            && Way(rdCable, "redragon.m690").Gate is null
            && RedragonMice.Linked(Hex("05 80 01 01 00 00 00 00")) == true && RedragonMice.Linked(Hex("05 80 00 02 00 00 00 00")) == false
            && RedragonMice.Battery(Hex("05 90 11 64 00 00 00 00")) == new BatteryRead(100)
            && RedragonMice.Battery(Hex("05 90 10 01 00 00 00 00")) == new BatteryRead(null, true)
            && RedragonMice.Name(rdRx) == "Redragon M690 PRO" && RedragonMice.Name(rdRx with { Name = "MACHENIKE M7 Gaming Mouse" }) is null);
    }

    private static void ScyroxPulsarAndMore(Action<string, bool> check)
    {
        var scyrox = Shape(0x395A, 0x000E, 0xFF00, 2, 2, 64, 64, outputIds: [0x08]);
        var scyMeasured = Pad(64, Hex("08 2E 00 03 32 01 01 03 00 03 00 08 00 00 0B")); scyMeasured[63] = 0x86;
        var scyUnlinked = Pad(64, Hex("08 2E 00 03 00 00 00 03 00 03 00 08 00 00 0B")); scyUnlinked[63] = (byte)scyUnlinked.Take(63).Sum(b => b);
        var scyProf = Pad(64, 0x08, 0x01, 0, 1, 2, 2, 0, 3); scyProf[20] = 0x3C;
        var pulsarRx = Shape(0x3710, 0x5403, 0xFFFF, 1, 3, 0, 0, 65, featureIds: [0x00]);
        var pulsarCab = pulsarRx with { Product = 0x3402 };
        var g3m = Shape(0x320F, 0x706E, 0xFF1C, 0x0092, outputIds: [0x04]);
        var df3 = Shape(0x391D, 0x1A01, 0xFF01, 0x0010, input: 65, output: 65, outputIds: [0x00]);
        var m1 = Shape(0x088D, 0x052F, 0xFF00, 1, 1, 0, 0, 33, featureIds: [0x0F], name: "Wireless-Receiver");
        var m1Frame = Hex("0F 00 30 02 EC 01 10 4D 35 33 36 01 06 4C 58 11 11 01 41 00 FF 00 FF D0 00 0C 31 BE 00 5B 81 2C C8");
        var m1Cable = (byte[])m1Frame.Clone(); m1Cable[18] = 100; m1Cable[19] = 1;
        var atkNl = Shape(0x373B, 0x108C, 0xFFB2, 1, input: 64, output: 64, outputIds: [0x05]);
        check("ATK Nearlink mice: report 5 when it is declared, the cable's report 4 otherwise, only on 0xFFB2; the request read back is none",
            BrandFamilies.Find(atkNl)!.Value.Ways.Single().Request.AsSpan(0, 5).SequenceEqual(new byte[] { 0x05, 0x00, 0x00, 0x1A, 0x00 })
            && BrandFamilies.Find(atkNl with { OutputIds = new HashSet<byte> { 0x04, 0x05 } })!.Value.Ways.Single().Name == "atk.nearlink"
            && BrandFamilies.Find(atkNl with { Product = 0x108B, OutputIds = new HashSet<byte> { 0x04 } })!.Value.Ways.Single().Name == "atk.nearlink-cable"
            && AtkOfficial.NearlinkBattery(AtkOfficial.NearlinkRequest(0x05)) is null
            && BrandFamilies.Find(atkNl with { UsagePage = 0xFF05 }) is not { Ways.Count: > 0 });
        HidShape VgnRyMs(int product, int iface) => Shape(0x391D, product, 0xFFFF, 2, iface, 0, 0, 65, null, [0x00]);
        var ryms = new byte[65]; ryms[3] = 88; ryms[9] = 1;
        check("VGN ryMs: 1A08 is asked on interface 1, not on 2; 1A04 on either; 1 at byte 9 is not refused",
            BrandFamilies.Find(VgnRyMs(0x1A08, 1)) is { Ways.Count: 1 } && BrandFamilies.Find(VgnRyMs(0x1A08, 2)) is { Ways.Count: 0 }
            && BrandFamilies.Find(VgnRyMs(0x1A04, 2)) is { Ways.Count: 1 } && RongyuanStatus.VgnRyMsBattery(ryms) == new BatteryRead(88));
        var atkHechi = Shape(0x373B, 0x1196, 0xFFA0, 2, input: 64, output: 64, outputIds: [0x0B]);
        var hechiInfo = Pad(64, 0x0B, 0x13, 0x3F, 0); hechiInfo[17] = 1; hechiInfo[18] = 77; hechiInfo[20] = 1;
        var hechiAway = Pad(64, 0x0B, 0x13, 0x3F, 0); hechiAway[18] = 77;
        check("Scyrox, Pulsar Sonix, HECATE G3M PRO, VGN Dragonfly3 SE, LINGBAO M1 Pro, and ATK Nearlink/HECHI",
            Named(scyrox, "Scyrox", "scyrox.status") && Named(Shape(0x395A, 0x0006, 0x00FF, 0x0200, 2, 64, 64, outputIds: [0x08]), "Scyrox", "scyrox.profile")
            && ScyroxMice.Status(scyMeasured) == new BatteryRead(50, true) && ScyroxMice.Status(scyUnlinked) == new BatteryRead(null, Asleep: true)
            && ScyroxMice.Profile(scyProf) == new BatteryRead(60)
            && Named(pulsarRx, "Pulsar", "pulsar.sonix") && Untaken(Shape(0x3710, 0x5406, 0xFF02, 2, 1, 17, 17))
            && Way(pulsarRx, "pulsar.sonix").Parse(Pad(65, Hex("00 01 08 81 01 00 00 18"))) == new BatteryRead(24)
            && Way(pulsarCab, "pulsar.sonix").Parse(Pad(65, Hex("00 01 08 81 01 00 00 18"))) == new BatteryRead(24, true)
            && Named(g3m, "HECATE G3M PRO", "hecate.g3m") && Report04Status.Hecate(Pad(64, 0x04, 0x20, 0, 0x1A, 0x06, 0, 0, 0, 64)) == new BatteryRead(64)
            && Report04Status.Hecate(Pad(64, 0x04, 0x20, 0, 0x1A, 0x06, 0, 0, 0xFE, 64)) is null
            && Named(df3, "VGN Dragonfly3 SE", "vgn.dragonfly3se") && VgnDragonfly3Se.Battery(Pad(64, 0xAA, 0x30, 0, 0, 0, 0, 0, 0, 72, 0)) == new BatteryRead(72)
            && VgnDragonfly3Se.Battery(Pad(64, 0xAA, 0x30, 0, 0, 0, 0, 0, 0, 72, 1)) is null
            && Named(m1, "LINGBAO M1 Pro", "lingbao.m1pro") && LingbaoM1Pro.Battery(m1Frame) == new BatteryRead(65) && LingbaoM1Pro.Battery(m1Cable) is null
            && Named(atkNl, "ATK Nearlink mouse", "atk.nearlink") && AtkOfficial.NearlinkBattery(Pad(64, 0x05, 1, 0, 0x1A, 6, 0, 0, 0, 0x50, 0)) == new BatteryRead(80)
            && Named(atkHechi, "ATK HECHI mouse", "atk.hechi") && AtkOfficial.HechiBattery(hechiInfo) == new BatteryRead(77, true)
            && AtkOfficial.HechiBattery(hechiAway) == new BatteryRead(null, Asleep: true) && AtkOfficial.HechiCableBattery(hechiAway) == new BatteryRead(77));
    }

    // Safety guard: collections owned by Dongles/Pushes/Headsets are not stolen by mouse families.
    private static void Others(Action<string, bool> check)
    {
        HidShape[] others =
        [
            Shape(0x373E, 0x001C, 0xFFFF, 0, 2, feature: 65, featureIds: [0x00]), Shape(0x1915, 0xAE11, 0xFFA0, 1, feature: 32, featureIds: [0x05]),
            Shape(0xA8A5, 0x2255, 0xFF01, 0x10, input: 65, output: 65, outputIds: [0x00]), Shape(0x3151, 0x402D, 0xFFFF, 2, 2, feature: 65, featureIds: [0x00]),
            Shape(0x3710, 0x3414, 0xFF02, 2, 1, 17, 17, outputIds: [0x08]), Shape(0x3554, 0xF5F7, 0xFF02, 2, 1, 17, 17, outputIds: [0x08]),
            Shape(0x249A, 0x5C2F, 0x0001, 0, 2, 33, 33, outputIds: [0x00]), Shape(0x1D57, 0xFA60, 0x000A, 1, 2),
            Shape(0x38A6, 0x0030, 0xFFAB, 1), Shape(0x03F0, 0x05B7, 0xFF13, 1),
        ];
        check("Mouse families: no collection owned by Dongles/Pushes/Headsets is taken, and AM Infinity 8K stays Rongyuan",
            others.All(Untaken)
            && BrandFamilies.Find(Shape(0x3151, 0x5007, 0xFFFF, 2, 2, feature: 65, featureIds: [0x00, 0x05])) is { Family.Brand: "Rongyuan receiver" });
    }
}
