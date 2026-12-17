using BrimDeck.Core;
using static BrandFamilyTests;

// Keyboard brand families: NuPhy (unified G-COME + wired HE/upgrader exclusions + WH80 converse), WOBKEY (BE & PMO RDR),
// Rongyuan (MonsGeek/AJAZZ/FL·ESPORTS/VGN ryMs/Veekos Page83/AJ159 F7), Sonix/Huafenda (incl. NUT75 & Apple 05AC:024F guard),
// Lofree (Apple 05AC:024F guard), RK, 3554:FA09, Rapoo keyboards, Alienware, URX, CHERRY MX 2.0S, ATK HFD/Bytech/YOGO 75.
static class BrandsKeyboardTests
{
    private static string[] Names((BrandFamily Family, IReadOnlyList<BrandWay> Ways)? found) => found is { } f ? [.. f.Ways.Select(way => way.Name)] : [];
    private static byte[] Hex(string text) => Convert.FromHexString(text.Replace(" ", ""));
    private static byte[] Padded(int length, string head) { var frame = new byte[length]; Hex(head).CopyTo(frame, 0); return frame; }
    private static byte[] Summed(int length, string head)
    {
        var frame = Padded(length, head);
        int sum = 0; for (int i = 0; i < length - 1; i++) sum += frame[i];
        frame[^1] = (byte)sum;
        return frame;
    }
    private static byte[] GcomeReply(byte cmd, byte len, ushort offset, params byte[] data)
    {
        var frame = new byte[64];
        frame[0] = 0xAA; frame[1] = cmd; frame[4] = len; frame[5] = (byte)offset; frame[6] = (byte)(offset >> 8);
        Array.Copy(data, 0, frame, 8, Math.Min(data.Length, 56));
        int sum = 0; for (int i = 4; i < 64; i++) sum += frame[i];
        frame[3] = (byte)sum;
        return frame;
    }

    private sealed class FakeLink(params byte[]?[] reads) : IHidExchange
    {
        private readonly Queue<byte[]?> _reads = new(reads);
        public List<byte[]> Written { get; } = [];
        public string Key => "fake-nuphy";
        public void Write(byte[] report) => Written.Add([.. report]);
        public byte[]? Read(int timeoutMs) => _reads.Count > 0 ? _reads.Dequeue() : null;
    }

    public static void Run(Action<string, bool> check)
    {
        NuPhy(check);
        WobRainy(check);
        Rongyuan(check);
        SonixAndHuafenda(check);
        LofreeRkAndFa09(check);
        RapooAndOthers(check);
    }

    private static void NuPhy(Action<string, bool> check)
    {
        var u1 = Shape(0x19F5, 0x2620, 0x0001, 0x0000, 1, input: 65, output: 65, outputIds: [0x00], name: "NuPhy U1 Dongle");
        // Safety guard: all wired-only HE PIDs, upgraders and DFU/Boot names must remain excluded.
        int[] excluded = [0x1021, 0x1025, 0x103D, 0x103E, 0x1041, 0x1045, 0x32F5, 0x6112, 0x1020, 0x072C, 0x6F01, 0x8A04, 0xAF0F, 0xFE00,
            0x6100, 0x6113, 0x6120, 0x6130, 0x6131, 0x6132, 0x6135, 0x6136, 0x6138, 0xFE70, 0xFE71, 0xFEE0, 0xFF02, 0xFF20, 0xFF5A];
        check("NuPhy collections & exclusions: unified 0x19F5 + WH80 converse (8F01/A011/6139); all wired-only HE, upgraders and Boot/DFU excluded",
            BrandFamilies.Find(u1) is { Family.Brand: "NuPhy" } fu1 && Names(fu1).SequenceEqual(["nuphy.func1", "nuphy.func0"])
            && BrandFamilies.Find(u1 with { Product = 0x1026, Name = "NuPhy Kick75" })?.Family.DisplayName(u1 with { Product = 0x1026 }) == "NuPhy Kick75"
            && new[] { 0x8F01, 0xA011, 0x6139 }.All(pid => BrimDeck.Core.NuPhy.IsWh80(pid)
                && BrandFamilies.Find(u1 with { Product = pid }) is { Family.Brand: "NuPhy" } fw
                && Names(fw).SequenceEqual(["nuphy.base", "nuphy.func1", "nuphy.func0", "nuphy.func2"])
                && fw.Ways[0] is { Transport: WayTransport.Converse, Converse: not null })
            && BrandFamilies.Find(u1 with { Usage = 0x0006 }) is null && BrandFamilies.Find(u1 with { InputLength = 33, OutputLength = 33 }) is null
            && excluded.All(pid => BrimDeck.Core.NuPhy.IsExcluded(pid) && BrandFamilies.Find(u1 with { Product = pid }) is null)
            && BrandFamilies.Find(u1 with { Product = 0x1050, Name = "NuPhy Upgrader" }) is null
            && BrandFamilies.Find(u1 with { Product = 0x1050, Name = "NuPhy DFU" }) is null);

        var req1 = BrimDeck.Core.NuPhy.Request(BrimDeck.Core.NuPhy.Profile1BatteryOffset);
        var baseMode0 = GcomeReply(0x04, 0x10, 0x0000, 0x00, 0x04);
        var baseMode2 = GcomeReply(0x04, 0x10, 0x0000, 0x02, 0x04);
        var validMode2 = GcomeReply(0x05, 0x01, 0x00A0, 0xCE);
        var corruptTrail = (byte[])validMode2.Clone(); corruptTrail[20] = 0x55;
        check("NuPhy G-COME protocol: AA 05/04 full 4..63 payload checksum, FA FB 07 push and FA FB 06 00 asleep",
            req1.Length == 65 && req1[..9].SequenceEqual(Hex("00 55 05 00 61 01 60 00 00"))
            && BrimDeck.Core.NuPhy.BaseRequest()[..9].SequenceEqual(Hex("00 55 04 00 10 10 00 00 00"))
            && BrimDeck.Core.NuPhy.BaseMode(baseMode0) == 0 && BrimDeck.Core.NuPhy.BaseMode([0x00, .. baseMode2]) == 2
            && BrimDeck.Core.NuPhy.BaseMode(GcomeReply(0x04, 0x10, 0x0000, 0x08, 0x04)) is null
            && BrimDeck.Core.NuPhy.Battery(Padded(65, "00 AA 05 00 96 01 60 00 00 35"), 0x0060) == new BatteryRead(53)
            && BrimDeck.Core.NuPhy.Battery(validMode2, BrimDeck.Core.NuPhy.Profile2BatteryOffset) == new BatteryRead(78, true)
            && BrimDeck.Core.NuPhy.Battery(corruptTrail, BrimDeck.Core.NuPhy.Profile2BatteryOffset) is null
            && BrimDeck.Core.NuPhy.Battery(Padded(64, "FA FB 07 00 01 32"), 0x0060) == new BatteryRead(50, true)
            && BrimDeck.Core.NuPhy.PushBattery(Padded(64, "FA FB 06 00")) == new BatteryRead(null, Asleep: true)
            && BrimDeck.Core.NuPhy.PushBattery(Padded(64, "FA FB 06 01")) is null && BrimDeck.Core.NuPhy.Battery(req1, 0x0060) is null);

        long now = 1000;
        var macLink = new FakeLink(Padded(64, "FA FB 06 01"), baseMode2, validMode2);
        var macRead = BrimDeck.Core.NuPhy.ReadGcome(macLink, () => now += 10);
        var gamingLink = new FakeLink(baseMode0, GcomeReply(0x05, 0x01, 0x0020, 0x41));
        var gamingRead = BrimDeck.Core.NuPhy.ReadGcome(gamingLink, () => now += 10);
        var pushLink = new FakeLink(Padded(64, "FA FB 07 00 02 55"));
        var asleepLink = new FakeLink(Padded(64, "FA FB 06 00"));
        var silentLink = new FakeLink();
        check("NuPhy ReadGcome converse: GetBase -> active mode offset (0/2), skips connected notice, short-circuits push/asleep/silence",
            macRead == new BatteryRead(78, true) && macLink.Written.Count == 2 && macLink.Written[1].SequenceEqual(BrimDeck.Core.NuPhy.Request(BrimDeck.Core.NuPhy.Profile2BatteryOffset))
            && gamingRead == new BatteryRead(65, false) && gamingLink.Written[1].SequenceEqual(BrimDeck.Core.NuPhy.Request(BrimDeck.Core.NuPhy.Profile0BatteryOffset))
            && BrimDeck.Core.NuPhy.ReadGcome(pushLink, () => now += 10) == new BatteryRead(85, true) && pushLink.Written.Count == 1
            && BrimDeck.Core.NuPhy.ReadGcome(asleepLink, () => now += 10) == new BatteryRead(null, Asleep: true)
            && BrimDeck.Core.NuPhy.ReadGcome(silentLink, () => now += 10) is null);
    }

    private static void WobRainy(Action<string, bool> check)
    {
        var rx = Shape(0x36B0, 0x3071, 0xFF60, 0x61, 1, 257, 257, outputIds: [0x00], name: "Rainy75 V2 Receiver");
        var cable = rx with { Product = 0x3075, Name = "Rainy75 V2" };
        var foundRx = BrandFamilies.Find(rx);
        var zeroTailBad = Padded(257, "00 BE BB 00 50 02 ED"); zeroTailBad[20] = 0x01;
        check("WOBKEY BE (Rainy75 V2 / Rainy98): 2.4G session open/close, bootloader exclusions, WOBHub stand-aside, gate and reply parsing",
            foundRx is { Family.Brand: "WOBKEY" } f && Names(foundRx).SequenceEqual(["wob.be", "wob.be-push"])
            && f.Family.StandAsideFor.Contains("WOBHub.exe")
            && f.Ways[0] is { GapMs: 300, Gate: not null, Before.Count: 1, After.Count: 1 }
            && f.Ways[1] is { Transport: WayTransport.Listen, Gate: null }
            && BrandFamilies.Find(cable) is { Ways: [{ Gate: null, Before.Count: 0 }] }
            && new[] { 0x3070, 0x3078, 0x3079, 0x3090, 0x3099, 0x343F, 0x352F, 0x3530, 0x3531 }.All(pid => BrandFamilies.Find(rx with { Product = pid }) is null)
            && BrimDeck.Core.WobRainy.Online(Hex("BE 65 05 01 ED")) == true && BrimDeck.Core.WobRainy.Online(Padded(257, "00 BE 65 05 00 ED")) == false
            && BrimDeck.Core.WobRainy.Battery(Padded(256, "BE BB 06 4E 00 ED")) == new BatteryRead(78)
            && BrimDeck.Core.WobRainy.Battery(Padded(257, "00 BE BB 00 50 02 ED")) == new BatteryRead(80, true)
            && BrimDeck.Core.WobRainy.Battery(Padded(256, "BE BB 0E 2D 02 00 00 00 00 00 00 00 00 ED")) == new BatteryRead(45, true)
            && BrimDeck.Core.WobRainy.Battery(zeroTailBad) is null && BrimDeck.Core.WobRainy.Battery(BrimDeck.Core.WobRainy.Request()) is null);

        var rdrRx = Shape(0x36B0, 0x3002, 0xFF60, 0x61, 1, 33, 33, outputIds: [0x00], name: "PMO Wave75 2.4G Receiver");
        var aurora = Shape(0x36B0, 0x3004, 0xFF60, 0x61, 1, 65, 65, outputIds: [0x00], name: "Aurora80");
        check("PMO / WOBKEY RDR: 3002 non-URX (generic dongles excluded), Aurora80/Wave75/Zen65 cables, and AA D0/30 parsing",
            BrandFamilies.Find(rdrRx) is { Family.Brand: "PMO / WOBKEY", Ways: [{ Name: "wob.rdr", Gate: not null, Before.Count: 1, After.Count: 1 }] }
            && BrandFamilies.Find(aurora) is { Family.Brand: "PMO / WOBKEY", Ways: [{ Gate: null }] } fa && fa.Family.DisplayName(aurora) == "PMO Aurora80"
            && BrandFamilies.Find(rdrRx with { Name = "URX Core75 Wireless" }) is { Family.Brand: "URX" }
            && BrandFamilies.Find(rdrRx with { Name = "2.4G Wireless Receiver" }) is null
            && BrimDeck.Core.WobRainy.RdrOnline(Padded(32, "AA D0 00 00 18 00 00 55 00 00 00 00 00 04")) == true
            && BrimDeck.Core.WobRainy.RdrOnline(Padded(33, "00 AA D0 00 00 18 00 00 55 00 00 00 00 00 01")) == false
            && BrimDeck.Core.WobRainy.RdrBattery(Padded(65, "00 AA 30 00 00 18 00 00 55 50 01")) == new BatteryRead(80, true)
            && BrimDeck.Core.WobRainy.RdrBattery(Padded(32, "AA 30 00 00 18 00 00 0F 50 00")) is null);
    }

    private static void Rongyuan(Action<string, bool> check)
    {
        var config = Shape(0x3151, 0x5026, 0xFFFF, 2, 2, 0, 0, 65, featureIds: [0x00]);
        var bare = RongyuanStatus.Request(false);
        var summed = RongyuanStatus.Request(true);
        var flDongle = config with { Vendor = RongyuanStatus.FlEsportsVendor, Product = RongyuanStatus.FlEsportsReceiver };
        // Regression (b3ee8d1f): 3151:4011 bare fallback & shared gen2 status-sum; FL·ESPORTS wired & 05AC:024F excluded.
        check("Rongyuan F7 (MonsGeek, AJAZZ 4011, FL·ESPORTS, VGN, CAROTMAS, shared gen2): bare/summed fallback and cable/05AC exclusions",
            BrandFamilies.Find(config) is { Family.Brand: "MonsGeek", Ways: [{ Name: "monsgeek.status" }] }
            && BrandFamilies.Find(config with { Product = 0x4011 }) is { Family.Brand: "AJAZZ" } aj && Names(aj).SequenceEqual(["ajazz.status", "ajazz.status-bare"])
            && aj.Ways[0].Request.SequenceEqual(summed) && aj.Ways[1].Request.SequenceEqual(bare)
            && BrandFamilies.Find(flDongle) is { Family.Brand: "FL·ESPORTS" } fl && Names(fl).SequenceEqual(["flesports.status", "flesports.status-sum"])
            && new[] { 0x0006, 0x0015, 0x0026, 0x9005 }.All(pid => BrandFamilies.Find(flDongle with { Product = pid }) is null)
            && BrandFamilies.Find(config with { Vendor = 0x05AC, Product = 0x024F }) is null
            && BrandFamilies.Find(config with { Product = 0x402D }) is null && BrandFamilies.Find(config with { Product = 0x4015 }) is null
            && BrandFamilies.Find(config with { Vendor = 0x3151, Product = 0x4017 }) is { Family.Brand: "Rongyuan receiver" } gen2 && Names(gen2).SequenceEqual(["rongyuan.status", "rongyuan.status-sum"])
            && BrandFamilies.Find(config with { Vendor = 0x39AB, Product = 0x9019 }) is { Family.Brand: "Rongyuan receiver" }
            && BrandFamilies.Find(config with { Vendor = 0x3151, Product = 0x5020 }) is { Ways: var mWays } && mWays[1].Parse(Padded(65, "00 00 70 37 01 00 01 03")) == new BatteryRead(55));

        byte[] F7(byte kb, byte ms, byte kbOff, byte msOff, byte paired) => Padded(65, $"00 00 {kb:X2} {ms:X2} {kbOff:X2} {msOff:X2} 01 {paired:X2}");
        var rymsShape = config with { Vendor = 0x391D, Product = 0x1A08, Interface = 1 };
        var rymsWay = BrandFamilies.Find(rymsShape)!.Value.Ways.Single();
        var veekos = config with { FeatureIds = new HashSet<byte> { 0x83 }, Name = "Veekos 2.4G Wireless Keyboard" };
        var aj159 = config with { Product = 0x5007, FeatureIds = new HashSet<byte> { 0x00, 0x05 } };
        check("Rongyuan parsers: F7 keyboard/mouse/asleep, VGN ryMs (60ms, iface 1 vs 2), Veekos Page83, AJ159 F7 and VGN cable",
            RongyuanStatus.Battery(F7(54, 0, 0, 1, 1)) == new BatteryRead(54)
            && RongyuanStatus.Battery(F7(0, 77, 1, 0, 2)) == new BatteryRead(77)
            && RongyuanStatus.Battery(F7(0, 77, 1, 1, 2)) == new BatteryRead(null, Asleep: true)
            && RongyuanStatus.MouseBattery(F7(70, 55, 1, 0, 3)) == new BatteryRead(55)
            && RongyuanStatus.Battery(bare) is null && RongyuanStatus.Battery(new byte[65]) is null
            && rymsWay is { Name: "vgn.status", GapMs: 60 } && BrandFamilies.Find(rymsShape with { Interface = 2 }) is { Ways.Count: 0 }
            && rymsWay.Parse(Padded(65, "00 00 00 5C 00 00 00 00")) == new BatteryRead(92)
            && rymsWay.Parse(Padded(65, "00 01 00 5C 00 00 00 02")) is null
            && rymsWay.Parse(Padded(65, "00 00 00 5C 00 01 00 02")) == new BatteryRead(null, Asleep: true)
            && BrandFamilies.Find(veekos) is { Ways: [{ Name: "monsgeek.page83", Transport: WayTransport.FeatureGet }] }
            && RongyuanStatus.Page83(Padded(65, "83 00 30 64 01 01 01 01")) == new BatteryRead(48) && RongyuanStatus.Page83(Padded(65, "83 00 30 32 01 01 01 01")) is null
            && RongyuanStatus.Page83(Padded(65, "83 00 30 64 01 01 01 02")) is null && RongyuanStatus.Page83(Padded(65, "83 00 30 64")) is null
            && BrandFamilies.Find(aj159) is { Ways: [{ Name: "rongyuan.status", Transport: WayTransport.Feature } aj159Way] } && aj159Way.Request.SequenceEqual(bare)
            && aj159Way.Parse(F7(0, 100, 1, 1, 2)) == new BatteryRead(null, Asleep: true) && aj159Way.Parse(F7(0, 64, 1, 0, 2)) == new BatteryRead(64)
            && BrandFamilies.Find(config with { Vendor = 0x391D, Product = 0x1004 }) is null && !Dongles.Twins.Contains(("391D:1A04", "391D:1004")));
    }

    private static void SonixAndHuafenda(Action<string, bool> check)
    {
        var raw = Shape(0x05AC, 0x024F, 0xFF60, 0x61, 3, 33, 33, outputIds: [0x00], name: "2.4G Wireless Receiver");
        var x87 = raw with { Vendor = 0x0C45, Product = 0xFEFE, Name = "" };
        var nut = Shape(0x0C45, 0xFEF9, 0xFF60, 0x61, 2, 65, 65, outputIds: [0x00], name: "NUT75 2.4G");
        var badSonix = Summed(32, "20 01 00 61"); badSonix[31] ^= 0x01;
        var hfdInfo = Padded(64, "55 10 18 00 00 00 00 00"); hfdInfo[24] = 2; hfdInfo[25] = 58;
        var hfdChg = (byte[])hfdInfo.Clone(); hfdChg[24] = 0; hfdChg[26] = 1;
        check("Sonix & Huafenda (05AC:024F, EWEADN X87 FEFE, WEIKAV NUT75): Apple keyboard guard, checksum, 33B/65B and 0x30/0x38 requests",
            Names(BrandFamilies.Find(raw)).SequenceEqual(["sonix.query", "huafenda.info"])
            && BrandFamilies.Find(Shape(0x05AC, 0x024F, 0x0001, 6, 0, name: "Apple Keyboard")) is null
            && BrandFamilies.Find(raw with { Interface = 4 }) is null
            && BrandFamilies.Find(x87) is { Family.Brand: "EWEADN" } && Names(BrandFamilies.Find(x87)).SequenceEqual(["eweadn.query", "huafenda.info"])
            && SonixQuery.Request() is { Length: 33 } sq && sq[1] == 0x20 && sq[32] == 0x21
            && SonixQuery.Battery(Summed(32, "20 01 00 61")) == new BatteryRead(97) && SonixQuery.Battery(badSonix) is null && SonixQuery.Battery(sq[1..]) is null
            && SonixQuery.HuafendaRequest(33)[..9].SequenceEqual(Hex("00 AA 10 18 00 00 00 00 00"))
            && SonixQuery.HuafendaRequest(65)[..9].SequenceEqual(Hex("00 AA 10 38 00 00 00 01 00"))
            && SonixQuery.Huafenda(hfdInfo) == new BatteryRead(58) && SonixQuery.Huafenda(hfdChg) == new BatteryRead(58, true)
            && SonixQuery.Huafenda(SonixQuery.HuafendaRequest(33)[1..]) is null
            && BrandFamilies.Find(nut) is { Family.Brand: "Huafenda keyboard", Ways: [var nutWay] } && nutWay.Request[..4].SequenceEqual(Hex("00 AA 10 30"))
            && BrandFamilies.Find(nut with { Name = "2.4G Receiver" }) is null
            && BrandFamilies.Find(nut with { Interface = 3, Name = "2.4G Receiver" })!.Value.Ways[0].Request[..4].SequenceEqual(Hex("00 AA 10 38")));
    }

    private static void LofreeRkAndFa09(Action<string, bool> check)
    {
        // Safety guard: Apple wired Aluminium Keyboard on 05AC:024F is never asked by Lofree.
        var lofree = Shape(0x05AC, 0x024F, 0xFF02, 2, 1, 17, 17, outputIds: [0x08], name: "2.4G Wireless Receiver");
        static byte[] LofreeReply(byte cmd, byte level, byte chg, byte status = 0)
        {
            var f = Padded(17, $"08 {cmd:X2} {status:X2} 00 00 00 {level:X2} {chg:X2} 0E CE");
            int s = 0; for (int i = 0; i < 16; i++) s += f[i];
            f[16] = (byte)(0x55 - s); return f;
        }
        var rk = Shape(0x258A, 0x01BB, 0xFF02, 2, 1, 20, 20, outputIds: [0x13]);
        static byte[] Fa09(params byte[] head) { var f = new byte[20]; head.CopyTo(f, 0); f[19] = (byte)f.Take(19).Sum(b => b); return f; }
        check("Lofree (Apple 05AC:024F guard), RK R98Pro V2 (identity gate) and 3554:FA09 model/battery parsing",
            BrandFamilies.Find(lofree) is { Family.Brand: "Lofree", Ways: [{ Name: "lofree.flow", Gate: not null }] }
            && BrandFamilies.Find(lofree with { Name = "Apple Keyboard" }) is null
            && BrandFamilies.Find(Shape(0x05AC, 0x024F, 0x0001, 6, 0, name: "Apple Keyboard")) is null
            && BrimDeck.Core.Lofree.Battery(LofreeReply(0x04, 57, 1)) == new BatteryRead(57, true)
            && BrimDeck.Core.Lofree.Battery(LofreeReply(0x04, 0, 0)) is null
            && BrimDeck.Core.Lofree.Online(LofreeReply(0x03, 1, 0)) == true && BrimDeck.Core.Lofree.Online(LofreeReply(0x03, 0, 0)) == false
            && BrandFamilies.Find(rk) is { Family.Brand: "RK", Ways: [{ Name: "rk.r98pro", Gate: not null }] }
            && RkKeyboard.IsR98ProV2(Summed(20, "13 05 01 00 06 0A 00 00 00 00 46")) == true
            && RkKeyboard.IsR98ProV2(Summed(20, "13 05 01 00 06 0B 00 00 00 00 46")) is null
            && RkKeyboard.Level(Summed(20, "13 4A 01 00 02 55")) == new BatteryRead(85) && RkKeyboard.Level(RkKeyboard.Request(0x4A)) is null
            && Dongles.Find(0x3554, 0xFA09, 0xFF02, "", 0, 1, 2, 20, 20, -1, new HashSet<byte> { 0x13 }) == Dongles.Protocol.Aula
            && Dongles.Find(0x3554, 0xFA09, 0xFF02, "", 0, 1, 2, 20, 20, -1, new HashSet<byte> { 0x08 }) is null
            && Dongles.AulaModel(Fa09(0x13, 0x05, 0x01, 0x00, 0x0A, 0x03, 0x00, 0x00, 0x00, 0x02, 0x12, 0x01)) == "LINGBAO K98"
            && Dongles.AulaModel(Fa09(0x13, 0x05, 0x01, 0x00, 0x0A, 0x03, 0x00, 0x00, 0x00, 0x09, 0x99)) is null
            && Dongles.AulaBattery(Fa09(0x13, 0x0A, 0x01, 0x00, 0x04, 0x05, 0x64, 0x01), "MCHOSE G75 Pro") == new BatteryRead(100)
            && Dongles.AulaBattery(Fa09(0x13, 0x4A, 0x01, 0x00, 0x02, 0x65, 0x00), "MCHOSE G75 Pro") is null);
    }

    private static void RapooAndOthers(Action<string, bool> check)
    {
        static byte[] Telink(byte level, int state) { var r = new byte[20]; r[0] = 0xBD; r[1] = 0x01; r[9] = level; r[10] = 0x40; r[11] = (byte)(state << 6 | 0x01); return r; }
        static byte[] Gcome(byte key, params byte[] data)
        {
            var f = new byte[64]; f[0] = 0xAA; f[1] = 0xA2; f[2] = key; f[4] = (byte)data.Length; data.CopyTo(f, 8);
            int sum = 0; for (int i = 4; i < 8 + data.Length; i++) sum = (sum + f[i]) & 0xFF;
            f[3] = (byte)sum;
            if (key != 0) for (int i = 3; i < 64; i++) f[i] ^= key;
            return [0x00, .. f];
        }
        var vt68 = Gcome(0x5A, 0xFA, 0xFB, 0x07, 0x00, 0x01, 0x4B);
        var vt68Bad = (byte[])vt68.Clone(); vt68Bad[10] ^= 0x01;
        check("Rapoo keyboards (V700DIY-98 0xBD, Telink A83/V700DIY-75, VT68 GCOME_AP): unmasking, checksums and sleep",
            Pushes.Find(0x24AE, 0x1924, 0xFF00, 1, 1, 20) == Pushes.Kind.RapooKeyboard
            && Pushes.Battery(Pushes.Kind.RapooKeyboard, Hex("BD 01 00 07 00 46 00 01 54 00")) == new BatteryRead(84)
            && Pushes.Battery(Pushes.Kind.RapooKeyboard, Hex("BD 01 00 07 00 46 00 02 32 00")) == new BatteryRead(50, true)
            && Pushes.Find(0x24AE, 0x4814, 0xFF00, 0x000E, 1, 20) == Pushes.Kind.RapooTelink
            && Pushes.Battery(Pushes.Kind.RapooTelink, Telink(66, 1)) == new BatteryRead(66)
            && Pushes.Battery(Pushes.Kind.RapooTelink, Telink(40, 2)) == new BatteryRead(40, true)
            && Pushes.Battery(Pushes.Kind.RapooTelink, Telink(66, 0)) is null
            && Pushes.Find(0x24AE, 0x4832, 0x0001, 0x0000, 0, 65) == Pushes.Kind.RapooGcome
            && Pushes.Find(0x24AE, 0x4832, 0x0001, 0x0006, 0, 65) is null
            && Pushes.Battery(Pushes.Kind.RapooGcome, vt68) == new BatteryRead(75, true)
            && Pushes.Battery(Pushes.Kind.RapooGcome, vt68Bad) is null
            && Pushes.Apply(Pushes.Kind.RapooGcome, new BatteryRead(60), Gcome(0x22, 0xFA, 0xFB, 0x06, 0x00)) == new BatteryRead(60, Asleep: true));

        var alienware = Shape(0x413C, 0x211D, 0xFF00, 1, 1, 65, 0, 65, featureIds: [0x00], name: "Alienware Pro KB Gaming Receiver");
        var urx = Shape(0x36B0, 0x3002, 0xFF60, 0x61, 1, 33, 33, outputIds: [0x00], name: "URX Core75 Wireless");
        var cherry = Shape(0x046A, 0x01E0, 0xFF1C, 0x0092, 1, outputIds: [0x04], name: "MX 2.0S Pro Dongle");
        var hfd = Shape(0x373B, 0x1152, 0xFF60, 0x61, -1, 33, 33, outputIds: [0x00]);
        var bytech = Shape(0x391D, 0x2A08, 0xFF60, 0x61, -1, 64, 64, outputIds: [0x09]);
        var yogo = Shape(0x373B, 0x1200, 0xFF60, 0x61, 3, 33, 33, outputIds: [0x00]);
        string? CherryBrand(HidShape s) => BrandFamilies.Find(s) is { } f && f.Ways.Count > 0 ? f.Family.Brand : null;
        check("CHERRY MX 2.0S WL Pro: the cable under its own name is read, another interface is not, PIXIU75's ids stay Dongles'; 7 not 0, 9 above 1 and another head are none",
            CherryBrand(cherry with { Product = 0x01DE, Name = "MX 2.0S WL Pro" }) == "CHERRY MX 2.0S" && CherryBrand(cherry with { Interface = 2 }) is null
            && Dongles.Find(0x046A, 0x01E4, 0xFF1C, "", 0, 1, 0x0092, 64, 64) == Dongles.Protocol.Cherry
            && Report04Status.Cherry(Padded(64, "04 20 00 1A 06 00 00 00 37 00")) == new BatteryRead(55)
            && Report04Status.Cherry(Padded(64, "04 20 00 1A 06 00 00 01 37 00")) is null
            && Report04Status.Cherry(Padded(64, "04 20 00 1A 06 00 00 00 37 02")) is null
            && Report04Status.Cherry(Padded(64, "04 00 00 1A 04 00 00 00 37 00")) is null);
        check("Alienware, URX, CHERRY MX 2.0S, ATK HFD, Bytech and ATK YOGO 75 keyboards",
            Names(BrandFamilies.Find(alienware)).SequenceEqual(["alienware.battery"]) && BrandFamilies.Find(alienware with { Product = 0x2113 }) is null
            && BrimDeck.Core.Alienware.Battery(Padded(64, "0E A1 13 04")) == new BatteryRead(19, true) && BrimDeck.Core.Alienware.Battery(Padded(64, "0E A1 00 00")) is null
            && Names(BrandFamilies.Find(urx)).SequenceEqual(["urx.via"]) && !BrimDeck.Core.Urx.Takes(urx with { Name = "PMO 2.4G Receiver" })
            && BrimDeck.Core.Urx.Battery(Padded(32, "08 00 07 4C")) == new BatteryRead(76) && BrimDeck.Core.Urx.Battery(Padded(32, "FF 07")) is null
            && BrandFamilies.Find(cherry) is { Family.Brand: "CHERRY MX 2.0S" } && BrandFamilies.Find(cherry with { Name = "MX 2.0S WL Pro" }) is null
            && Report04Status.Cherry(Padded(64, "04 20 00 1A 06 00 00 00 3A 01")) == new BatteryRead(58, true) && Report04Status.Cherry(Report04Status.SumRequest()) is null
            && BrandFamilies.Find(hfd) is { Family.Brand: "ATK HFD keyboard" } && AtkOfficial.HfdBattery(Padded(33, "00 02 96 24 4B 01")) == new BatteryRead(75, true)
            && AtkOfficial.HfdBattery(AtkOfficial.HfdRequest()) is null
            && BrandFamilies.Find(bytech) is { Ways: [{ Name: "bytech.battery" }] } && Names(BrandFamilies.Find(bytech with { Product = 0x2A03, OutputIds = new HashSet<byte> { 0x00 } })).Length == 0
            && AtkOfficial.BytechRequest(0x09, 0x09)[63] == 0x6E && AtkOfficial.BytechBattery(Padded(64, "00 87 00 00 01 00 02 3C 10")) == new BatteryRead(60, true)
            && BrandFamilies.Find(yogo) is { Family.Brand: "ATK Evision V2 keyboard", Ways: [{ Before.Count: 1, After.Count: 0 }] }
            && AtkOfficial.YogoBattery(Padded(32, "AA 30 00 00 00 02 00 00 4E 02")) == new BatteryRead(78, true)
            && AtkOfficial.YogoBattery(Padded(32, "AA 30 FF 00 00 02 00 00 4E 02")) is null);
    }
}
