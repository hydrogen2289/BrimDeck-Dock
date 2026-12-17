using BrimDeck.Core;

// ZhuAudio (Z HUB & C-Media), GravaStar (Bytech 372E, 8K multi-frame converse & UUID, V75 Ultra/NuPhy exclusion, KC mice, Mercury Compx),
// and Bytech 916 cables/receivers.
static class BrandsZhuaudioGravaStarTests
{
    private static HidShape Shape(int vendor, int product, int page, int usage = 1, int input = 64, int output = 64, byte[]? outputIds = null)
        => BrandFamilyTests.Shape(vendor, product, page, usage, -1, input, output, 0, outputIds, null);
    private static byte[] Hex(string hex, int length = 0)
    {
        var bytes = Convert.FromHexString(hex.Replace(" ", ""));
        return bytes.Length >= length ? bytes : BrandFamilies.Frame(length, bytes);
    }
    private static string? Brand(HidShape shape) => BrandFamilies.Find(shape)?.Family.Brand;

    public static void Run(Action<string, bool> check)
    {
        Zhuaudio(check);
        GravaStarKeyboardAndBytech(check);
        GravaStar8K(check);
        GravaStarGcomeKcAndCompx(check);
    }

    private static void Zhuaudio(Action<string, bool> check)
    {
        var dongle = Shape(0x3654, 0x5055, 0xFF00, 1, 64, 64, [0xCD]);
        var way = BrandFamilies.Find(dongle)!.Value.Ways[0];
        check("ZhuAudio Z HUB: report 0xCD collection guard, CRC-16/ARC, link gate, and battery/notice parsing",
            Brand(dongle) == "ZhuAudio" && way.Name == "zhuaudio.battery" && way.Gate!.SequenceEqual(BrimDeck.Core.Zhuaudio.DongleRequest(0x02))
            && BrandFamilies.Find(dongle)!.Value.Family.Kind(dongle) == DeviceKind.Headphones
            && Brand(Shape(0x3654, 0x5055, 0xFF00, 1, 64, 64, [0x01])) is null && Brand(Shape(0x3654, 0x6901, 0xFF00, 1, 64, 64, [0xCD])) != "ZhuAudio"
            && BrimDeck.Core.Zhuaudio.Crc("123456789"u8) == 0xBB3D
            && BrimDeck.Core.Zhuaudio.Linked(Hex("05 08 AA CC 00 02 C0 A0 02 01", 64)) == true
            && BrimDeck.Core.Zhuaudio.Linked(Hex("05 AA CC 00 02 01 60 02 00", 64)) == false
            && BrimDeck.Core.Zhuaudio.Linked(Hex("05 08 AA CC 00 02 C0 A1 02 01", 64)) is null
            && BrimDeck.Core.Zhuaudio.Battery(Hex("05 EE 80 00 0E 00 FF 01 01 FC AA FF 01 05 FE 07 4B 00 00 AA", 64)) == new BatteryRead(75)
            && BrimDeck.Core.Zhuaudio.Battery(Hex("05 0B EE 80 00 09 00 FF 01 05 FE 07 CB 00 00 AA", 64)) == new BatteryRead(75, true)
            && BrimDeck.Core.Zhuaudio.Battery(Hex("05 EE 80 00 08 00 FF 01 04 07 4B 00 00 AA", 64)) == new BatteryRead(75)
            && BrimDeck.Core.Zhuaudio.Battery(Hex("05 EE 80 00 09 00 FF 01 05 FE 07 80 00 00 AA", 64)) is null
            && BrimDeck.Core.Zhuaudio.Battery(BrimDeck.Core.Zhuaudio.PropertyRequest(0x07)) is null);

        // Safety guard: only the 5 INF pairs are taken; dropped pairs 0D8C:0334 (iKF) and 0E6A:0110 (AULA G7) stay excluded.
        check("ZhuAudio C-Media: 5 INF pairs on 0xFF90 report 0x55, dropped 0D8C:0334/0E6A:0110 excluded, and 55 65 state parsing",
            BrimDeck.Core.Zhuaudio.CmediaHeadsets.Length == 5
            && !BrimDeck.Core.Zhuaudio.CmediaHeadsets.Contains((0x0D8C, 0x0334)) && !BrimDeck.Core.Zhuaudio.CmediaHeadsets.Contains((0x0E6A, 0x0110))
            && Brand(Shape(0x0D8C, 0x0334, 0xFF90, 1, 64, 64, [0x55])) != "ZhuAudio C-Media"
            && Brand(Shape(0x0E6A, 0x0110, 0xFF90, 1, 64, 64, [0x55])) != "ZhuAudio C-Media"
            && Brand(Shape(0x20F8, 0xA962, 0xFF90, 1, 64, 64, [0x55])) == "ZhuAudio C-Media"
            && Brand(Shape(0x4C4A, 0x4255, 0xFF90, 1, 64, 64, [0x55])) == "ZhuAudio C-Media"
            && BrimDeck.Core.Zhuaudio.CmediaBattery(Hex("55 65 50 02", 64)) == new BatteryRead(80)
            && BrimDeck.Core.Zhuaudio.CmediaBattery(Hex("55 65 50 03", 64)) == new BatteryRead(80, true)
            && BrimDeck.Core.Zhuaudio.CmediaBattery(Hex("55 65 00 1A", 64)) == new BatteryRead(null, Asleep: true)
            && BrimDeck.Core.Zhuaudio.CmediaBattery(Hex("55 65 50 20", 64)) is null && BrimDeck.Core.Zhuaudio.CmediaBattery(BrimDeck.Core.Zhuaudio.CmediaRequest()) is null);
    }

    private static void GravaStarKeyboardAndBytech(Action<string, bool> check)
    {
        var cable = Shape(0x372E, 0x10E5, 0xFF60, 0x61, 64, 64, [0x01]);
        var hero = BrandFamilyTests.Shape(0x372E, 0x103E, 0xFF60, 0x61, -1, 64, 64, 0, [0x09], null, "HERO 68 XS");
        check("GravaStar & Bytech 372E keyboards: nonzero VIA report guard (plain report 0 and Beiyin excluded), check byte and UUID parsing",
            Brand(cable) == "GravaStar keyboard" && BrandFamilies.Find(cable with { OutputIds = new HashSet<byte> { 0x00 } }) is { Ways.Count: 0 }
            && AtkOfficial.BytechRequest(0x01, 0x01)[63] == 0x76
            && AtkOfficial.BytechBattery(Hex("01 87 00 00 01 00 02 50 10", 64)) == new BatteryRead(80, true)
            && AtkOfficial.BytechBattery(Hex("01 87 00 00 01 00 02 50 01", 64)) == new BatteryRead(80)
            && BrandFamilies.Find(hero) is { Family.Brand: "Bytech keyboard (372E)" } h && h.Family.DisplayName(hero) == "AULA HERO 68 XS"
            && Brand(hero with { OutputIds = new HashSet<byte> { 0x00 } }) is null && Brand(hero with { Product = 0x1026 }) is null
            && Bytech372E.Packet(0x09, 0x87, 0x00).SequenceEqual(AtkOfficial.BytechRequest(0x09, 0x09))
            && Bytech372E.Uuid(Hex("09 82 01 00 01 00 06 12 00 00 00 00 10", 64)) == 0x120000000010UL
            && Bytech372E.Uuid(Hex("09 87 00 00 01 00 02 50 10", 64)) is null
            && Bytech372E.ModelOf(0x12000000000A) == "AULA HERO 68 Air" && Bytech372E.ModelOf(0x99) == "");

        HidShape Wired916(int vendor, int product, byte report) => BrandFamilyTests.Shape(vendor, product, 0xFF02, 1, -1, 64, 0, 520, null, [report]);
        var rx916 = Shape(0x379A, 0xA002, 0xFF02, 2, 20, 20, [0x13]);
        check("Bytech 916 cables & receivers: 520B feature cables (excluding AULA SC380 Pro 0138), 20B 0x13 receivers, and VGN bykeyboard",
            BrandFamilies.Find(Wired916(0x258A, 0x010C, 6)) is { Family.Brand: "VGN keyboard" } vxe && vxe.Family.DisplayName(Wired916(0x258A, 0x010C, 6)) is null
            && BrandFamilies.Find(Wired916(0x258A, 0x019D, 5)) is { Family.Brand: "Bytech 916 keyboard" }
            && BrandFamilies.Find(BrandFamilyTests.Shape(0x258A, 0x0138, 0xFF02, 2, -1, 64, 64, 520, null, [9])) is not { Family.Brand: "Bytech 916 keyboard" or "VGN keyboard" }
            && Bytech916.Battery(6, Hex("06 87 00 00 01 00 02 00 50 01")) == new BatteryRead(80)
            && Bytech916.Battery(9, Hex("06 87 00 00 01 00 02 00 50 01")) is null
            && Bytech916.ReceiverBattery(Hex("13 4A 01 00 02 50 10", 20)) == new BatteryRead(80, true) && Bytech916.ReceiverBattery(VgnV108.Request()) is null
            && BrandFamilies.Find(rx916) is { Family.Brand: "Bytech 916 receiver" }
            && BrandFamilies.Find(rx916 with { Vendor = 0x258A, Product = 0x0233 }) is not { Family.Brand: "Bytech 916 receiver" }
            && BrandFamilies.Find(Shape(0x391D, 0x200B, 0xFF60, 0x61, 64, 64, [0x09])) is { Family.Brand: "Bytech keyboard" });
    }

    private sealed class Receiver8K(string key, byte reportId, byte[] reply, bool? linked = null, bool ack = true, byte[]? uuid = null) : IHidExchange
    {
        public readonly List<byte[]> Written = [];
        public int UuidAsked;
        private readonly Queue<byte[]> _inbox = new();
        private int _sync = 3;
        private bool _noticed;
        private byte _command;
        public string Key => key;
        public void Write(byte[] report)
        {
            Written.Add(report);
            if (GravaStar.ParseFrame(report) is not { Ack: false } frame) return;
            if (frame.Number == 1 && frame.Piece.Length > 1) _command = frame.Piece[1];
            if (!_noticed && linked is { } l) { _noticed = true; _inbox.Enqueue(BrandFamilies.Frame(20, reportId, 0x0A, 0x01, 0x00, 0x04, 0x02, (byte)(l ? 1 : 0))); }
            if (!ack) return;
            _inbox.Enqueue(GravaStar.AckOf(reportId, report));
            if (frame.Number != frame.Count || linked == false) return;
            if (_command == 0x82) UuidAsked++;
            var answer = _command == 0x82 ? uuid : reply;
            if (answer is not null) foreach (var f in GravaStar.Frames(reportId, answer, ref _sync)) _inbox.Enqueue(f);
        }
        public byte[]? Read(int timeoutMs) => _inbox.Count > 0 ? _inbox.Dequeue() : null;
    }

    private sealed class FailingUuid(string key, byte[] reply) : IHidExchange
    {
        private readonly Receiver8K _inner = new(key, 0x01, reply);
        public string Key => key;
        public void Write(byte[] report)
        {
            if (GravaStar.ParseFrame(report) is { Ack: false, Number: 1 } frame && frame.Piece.Length > 1 && frame.Piece[1] == 0x82) throw new TimeoutException();
            _inner.Write(report);
        }
        public byte[]? Read(int timeoutMs) => _inner.Read(timeoutMs);
    }

    private static byte[] UuidReply(ulong uuid)
    {
        var r = Hex("01 82 01 00 01 00 06", 64);
        for (int i = 0; i < 6; i++) r[7 + i] = (byte)(uuid >> (8 * (5 - i)));
        return r;
    }

    private static void GravaStar8K(Action<string, bool> check)
    {
        int sync = 0;
        var frames = GravaStar.Frames(0x01, AtkOfficial.BytechRequest(0x01, 0x01), ref sync);
        var ackOf = GravaStar.AckOf(0x01, frames[0]);
        check("GravaStar 8K framing: 5-frame split, checksum, ACK round-trip and bad-sum rejection",
            frames.Count == 5 && frames.All(f => f.Length == 20) && sync == 5
            && frames[0][19] == GravaStar.Sum(frames[0].AsSpan(1, 18)) && GravaStar.ParseFrame(frames[4])!.Value.Piece.Length == 8
            && GravaStar.ParseFrame(ackOf) is { Ack: true, Sync: 1, Count: 5, Number: 1 }
            && GravaStar.ParseFrame([.. frames[0][..19], (byte)(frames[0][19] + 1)]) is null);

        var reply = Hex("01 87 00 00 01 00 02 50 10", 64);
        var hero = UuidReply(0x120000000010);
        string key = Guid.NewGuid().ToString();
        var receiver = new Receiver8K(key, 0x01, reply, uuid: hero);
        var read = GravaStar.ReceiverBattery(receiver, 0x01);
        var again = new Receiver8K(key, 0x01, reply, uuid: hero);
        var second = GravaStar.ReceiverBattery(again, 0x01);
        check("GravaStar 8K converse: reassembles battery + ACKs, asks UUID once (HERO/K98 Pro/neutral), and continues sync across reads",
            read is { Percent: 80, Charging: true, Model: "AULA HERO 68 XS" } && receiver.UuidAsked == 1 && receiver.Written.Count == 20
            && GravaStar.ParseFrame(again.Written[0]) is { Sync: 3 } && again.UuidAsked == 0 && second?.Model == "AULA HERO 68 XS"
            && GravaStar.ReceiverBattery(new Receiver8K(Guid.NewGuid().ToString(), 0x01, reply, uuid: UuidReply(0x14000000000C)), 0x01)?.Model == "GravaStar Mercury K98 Pro"
            && GravaStar.ReceiverBattery(new Receiver8K(Guid.NewGuid().ToString(), 0x01, reply, uuid: UuidReply(0x130000000001)), 0x01)?.Model == "8K Wireless Keyboard"
            && GravaStar.ReceiverBattery(new Receiver8K(Guid.NewGuid().ToString(), 0x01, Hex("87 00 00 01 00 02 50 00", 63), uuid: Hex("82 01 00 01 00 06 12 00 00 00 00 10", 63)), 0x01) is { Percent: 80, Model: "AULA HERO 68 XS" });

        var off = new Receiver8K(Guid.NewGuid().ToString(), 0x01, reply, linked: false, uuid: hero);
        var silent = new Receiver8K(Guid.NewGuid().ToString(), 0x01, reply, ack: false);
        long now = 0;
        var mute = new Receiver8K(Guid.NewGuid().ToString(), 0x01, reply);
        var first = GravaStar.ReceiverBattery(mute, 0x01, () => now += 50);
        GravaStar.ReceiverBattery(mute, 0x01, () => now += 50);
        int askedAfterTwo = mute.Written.Count(w => GravaStar.ParseFrame(w) is { Ack: false, Number: 1, Count: 5 });
        GravaStar.ReceiverBattery(mute, 0x01, () => now += 50);
        var dongle = Shape(0x372E, 0x106C, 0xFF60, 0x61, 20, 20, [0x01]);
        check("GravaStar 8K edge cases: unlinked asleep, 3-retry no-ACK cap, UUID write error keeps level, UUID capped at 2 asks, and 20B collection guard",
            GravaStar.ReceiverBattery(off, 0x01) == new BatteryRead(null, Asleep: true) && off.UuidAsked == 0
            && GravaStar.ReceiverBattery(silent, 0x01) is null && silent.Written.Count == 3
            && GravaStar.ReceiverBattery(new FailingUuid(Guid.NewGuid().ToString(), reply), 0x01) is { Percent: 80, Charging: true, Model: null }
            && first is { Percent: 80, Model: null } && askedAfterTwo == 4
            && mute.Written.Count(w => GravaStar.ParseFrame(w) is { Ack: false, Number: 1, Count: 5 }) == askedAfterTwo + 1
            && BrandFamilies.Find(dongle) is { Family.Brand: "GravaStar 8K receiver", Ways: [{ Transport: WayTransport.Converse }] }
            && BrandFamilies.Find(dongle with { InputLength = 64, OutputLength = 64 }) is null
            && BrandFamilies.Find(dongle with { OutputIds = new HashSet<byte> { 0x00 } }) is { Ways.Count: 0 });
    }

    private static void GravaStarGcomeKcAndCompx(Action<string, bool> check)
    {
        var v75 = Shape(0x19F5, 0xFB8E, 0x0001, 0x0000, 65, 65, [0x00]);
        var s1Pro = Shape(0x362D, 0xFF1C, 0xFFC1, 0x01, 64, 64, [0xB3, 0xB5]);
        check("GravaStar V75 Ultra (NuPhy exclusion), KC mice (B5 03 link gate) and Mercury Compx mice",
            new[] { 0xFB8E, 0xFB96, 0xFB97, 0xFB98 }.All(p => BrandFamilies.Find(v75 with { Product = p }) is { Family.Brand: "GravaStar V75 Ultra", Ways.Count: 1 } f
                && f.Ways[0].Request.SequenceEqual(NuPhy.Request(NuPhy.Profile0BatteryOffset)) && !NuPhy.Takes(v75 with { Product = p }))
            && BrandFamilies.Find(v75 with { Product = 0xB016 }) is null && BrandFamilies.Find(v75 with { Product = 0xAF78 }) is null
            && BrandFamilies.Find(s1Pro) is { Family.Brand: "GravaStar mouse", Ways: [{ Gate: [0xB5, 0x03, ..] }] } rx && rx.Family.DisplayName(s1Pro) == "GravaStar S1 Pro"
            && BrandFamilies.Find(s1Pro with { Product = 0xFF1A }) is { Ways: [{ Gate: null }] }
            && BrandFamilies.Find(s1Pro with { Product = 0xFF09 }) is { Family.Brand: "RIDLAG mouse" }
            && GravaStar.KcLinked(Hex("B6 03 00 00 00 00 00 01", 21)) == true && GravaStar.KcLinked(Hex("B6 03", 21)) == false && GravaStar.KcLinked(Hex("B4 06", 21)) is null
            && Dongles.Find(0x3554, 0xF54B, 0xFF02, "", 0, 1, 2, 17, 17) == Dongles.Protocol.CompxFramed
            && Dongles.Find(0x3554, 0xF54B, 0xFF02, "", 0, 1, 2, 20, 20) is null && Dongles.CompxKind(0x3554, 0xF54B) == DeviceKind.Mouse);
    }
}
