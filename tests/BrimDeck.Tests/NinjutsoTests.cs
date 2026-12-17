using BrimDeck.Core;
using static BrandFamilyTests;

// Ninjutso PixArt mice (Sora V3, TEN / TEN AIR), Nordic 0x1915 (Sora V2 cables & Sprime PM1),
// Sora V2 AE1C legacy 704-byte settings read, and receiver/cable twin shadowing.
static class NinjutsoTests
{
    private static byte[] Hex(string text) => Convert.FromHexString(text.Replace(" ", ""));
    private static byte[] Pad(int length, params byte[] head) { var f = new byte[length]; head.CopyTo(f, 0); return f; }

    public static void Run(Action<string, bool> check)
    {
        Pixart(check);
        NordicAndLegacy(check);
        Twins(check);
    }

    private static void Pixart(Action<string, bool> check)
    {
        static HidShape Pix(int product, int page = 0xFF01, int usage = 0x0001, int feature = 16, byte[]? featureIds = null, string name = "")
            => Shape(NinjutsoMice.Vendor, product, page, usage, 2, feature: feature, featureIds: featureIds ?? [0x06], name: name);

        var soraRx = Pix(0xEB02, name: "Ninjutso Sora V3");
        var soraCable = Pix(0xE010, name: "Ninjutso Sora V3");
        var tenRx = Pix(0xEB01, name: "Ninjutso Ten Air");
        var tenCable = Pix(0xE020, name: "Ninjutso Ten Air");
        check("Ninjutso PixArt collections: receivers gate with 0x13, cables query directly, naming & foreign-device exclusions",
            new[] { soraRx, soraCable, tenRx, tenCable, Pix(0xEA01), Pix(0xEB03), Pix(0xE021), Pix(0xEB02, 0x01FF, 0x0100, 64) }.All(s =>
                BrandFamilies.Find(s) is { Family: { Brand: "Ninjutso", Prefix: "ninjutso" } fam, Ways: [{ Name: "ninjutso.pixart", Transport: WayTransport.Feature, Then: not null, Charging: not null }] }
                && fam.Kind(s) == DeviceKind.Mouse)
            && BrandFamilies.Find(soraRx)!.Value.Ways.Single().Gate!.SequenceEqual(NinjutsoMice.Request(NinjutsoMice.OnlineCommand))
            && BrandFamilies.Find(soraCable)!.Value.Ways.Single().Gate is null
            && BrandFamilies.Find(soraRx)!.Value.Family.DisplayName(soraRx) == "Ninjutso Sora V3"
            && BrandFamilies.Find(tenRx)!.Value.Family.DisplayName(tenRx) is null
            && BrandFamilies.Find(tenCable)!.Value.Family.DisplayName(tenCable with { Name = "" }) == "Ninjutso TEN / TEN AIR"
            && BrandFamilies.Find(Pix(0xEB02, featureIds: [0x03, 0x07])) is { Ways.Count: 0 }
            && BrandFamilies.Find(Pix(0xEB02, page: 0xFF00)) is null && BrandFamilies.Find(Pix(0xEB02, feature: 15)) is null
            && BrandFamilies.Find(Pix(0x522C)) is null);

        var reqBat = NinjutsoMice.Request(NinjutsoMice.BatteryCommand);
        var reqChg = NinjutsoMice.Request(NinjutsoMice.ChargingCommand);
        var reqOn = NinjutsoMice.Request(NinjutsoMice.OnlineCommand);
        var capBat85 = Hex("06 12 00 00 00 00 01 00 55 3b 8a 00 00 00 00 00");
        var capChgOn = Hex("06 11 00 00 00 00 01 00 01 3b 8a 00 00 00 00 00");
        check("Ninjutso PixArt protocol: 16B requests, battery/charging/online replies, and echo/bounds/short rejections",
            reqBat.Length == 16 && reqBat[..5].SequenceEqual(Hex("06 12 00 00 01"))
            && NinjutsoMice.Battery(capBat85) == new BatteryRead(85)
            && NinjutsoMice.Charging(capChgOn) == true && NinjutsoMice.Charging(Hex("06 11 00 00 00 00 01 00 00 3b 8a 00 00 00 00 00")) == false
            && NinjutsoMice.Online(Hex("06 13 00 00 00 00 01 00 01 00 00 00 00 00 00 00")) == true
            && NinjutsoMice.Online(Hex("06 13 00 00 00 00 01 00 00 00 00 00 00 00 00 00")) == false
            && NinjutsoMice.Battery(reqBat) is null && NinjutsoMice.Charging(reqChg) is null && NinjutsoMice.Online(reqOn) is null
            && NinjutsoMice.Battery(capChgOn) is null && NinjutsoMice.Battery(Hex("06 12 00 00 00 00 01 00 00 00 00 00 00 00 00 00")) is null
            && NinjutsoMice.Battery(Hex("06 12 00 00 00 00 01 00 65 00 00 00 00 00 00 00")) is null
            && NinjutsoMice.Online(Hex("06 13 00 00 00 00 01 00 02 00 00 00 00 00 00 00")) is null && NinjutsoMice.Battery(capBat85[..15]) is null);
    }

    private static byte[] Settings(byte level, byte charging, byte at701 = 0)
    {
        var r = new byte[704]; r[0] = 0x04; r[1] = 0x26; r[16] = level; r[17] = charging; r[100] = 0xFF; r[701] = at701;
        int sum = 0; for (int i = 0; i < 701; i++) sum += r[i];
        r[702] = (byte)sum; r[703] = (byte)(sum >> 8);
        return r;
    }

    private static void NordicAndLegacy(Action<string, bool> check)
    {
        int[] soraCables = [0xAE11, 0xAE12, 0xAE13, 0xAE14, 0xAE15, 0xAE16];
        int[] sprimeAll = [0xAC1C, 0xAD8C, 0xAC11, 0xAC12, 0xAC13];
        byte[] Reply(byte level, byte charging, byte full, byte online)
        {
            var r = new byte[32]; r[0] = 0x05; r[1] = 0x15; r[9] = level; r[10] = charging; r[11] = full; r[12] = online; return r;
        }
        check("Nordic 0x1915: Sora V2 cables & Sprime PM1 matching, cable online=0 handling and full/charging 0%->100% mapping",
            Dongles.Find(0x1915, 0xAE8A, 0xFFA0, "", 32) == Dongles.Protocol.Nordic && Dongles.Find(0x1915, 0xAE8A, 0xFF02, "", 32) is null
            && soraCables.All(p => Dongles.Find(0x1915, p, 0xFFA0, "", 32) == Dongles.Protocol.Nordic && Dongles.IsNordicCable(p) && !Dongles.IsSprime(p))
            && sprimeAll.All(p => Dongles.Find(0x1915, p, 0xFFA0, "", 32) == Dongles.Protocol.Nordic && Dongles.IsSprime(p))
            && !Dongles.IsNordicCable(0xAE1C) && !Dongles.IsNordicCable(0xAC1C) && Dongles.IsNordicCable(0xAC11)
            && Dongles.NordicBattery(Reply(66, 0, 0, 0), cable: true) == new BatteryRead(66, true)
            && Dongles.NordicBattery(Reply(0, 1, 1, 0), cable: true) == new BatteryRead(100, false)
            && Dongles.NordicBattery(Reply(0, 1, 0, 0), cable: true) == new BatteryRead(100, true)
            && Dongles.NordicBattery(Dongles.NordicRequest(32), cable: true) is null
            && Dongles.NordicBattery(Reply(0, 1, 1, 1), cable: false) == new BatteryRead(100, false));

        // Legacy 704-byte settings read on AE1C ("Ninjutso Sora V2" alone).
        var sizes = new Dictionary<byte, int> { [0x04] = 704, [0x05] = 32 };
        var wrongSum = Settings(80, 0); wrongSum[702] ^= 0x01;
        check("Ninjutso AE1C legacy 704B settings: strict collection/name guard, profile & checksummed 704B battery parsing",
            Dongles.NinjutsoLegacy(0xAE1C, "Ninjutso Sora V2", 1, 704, sizes)
            && !Dongles.NinjutsoLegacy(0xAE1C, "Ninjutso Sora V2 8K", 1, 704, sizes)
            && !Dongles.NinjutsoLegacy(0xAE1C, "Ninjutso Sora V2", 2, 704, sizes)
            && !Dongles.NinjutsoLegacy(0xAE1C, "Ninjutso Sora V2", 1, 704, new Dictionary<byte, int> { [0x04] = 704, [0x05] = 33 })
            && !Dongles.NinjutsoLegacy(0xAE11, "Ninjutso Sora V2", 1, 704, sizes)
            && Dongles.NinjutsoProfileRequest().SequenceEqual(Pad(32, 0x05, 0x0D, 0, 0, 0x01, 0, 0, 0x16))
            && Dongles.NinjutsoSettingsRequest(3).SequenceEqual(Pad(704, 0x04, 0x26, 0, 0, 0x01, 0, 3))
            && Dongles.NinjutsoProfile(Pad(32, 0x05, 0, 0, 0, 0, 0, 0, 0, 0, 2)) == 2 && Dongles.NinjutsoProfile(Pad(33, 0x05)) is null
            && Dongles.NinjutsoSettingsBattery(Settings(80, 0)) == new BatteryRead(80)
            && Dongles.NinjutsoSettingsBattery(Settings(57, 1, at701: 0x33)) == new BatteryRead(57, true)
            && Dongles.NinjutsoSettingsBattery(Settings(0, 0)) == new BatteryRead(0)
            && Dongles.NinjutsoSettingsBattery(wrongSum) is null && Dongles.NinjutsoSettingsBattery(Settings(101, 0)) is null
            && Dongles.NinjutsoSettingsBattery(Settings(80, 2)) is null && Dongles.NinjutsoSettingsBattery(Settings(80, 0)[..703]) is null);
    }

    private static void Twins(Action<string, bool> check)
    {
        static DeviceBattery Entry(string key, int vendor, int product, bool asleep)
            => new(key, "Mouse", DeviceKind.Mouse, DeviceSource.Hid, 85) { Asleep = asleep, Hardware = Devices.Hardware(vendor, product) };
        static bool Shadows(int vendor, int rx, int wire)
        {
            var r = Entry("rx", vendor, rx, true); var c = Entry("wire", vendor, wire, false);
            return Dongles.Shadowed(r, [r, c]) && !Dongles.Shadowed(c, [r, c]);
        }
        check("Ninjutso & Sprime twins: sleeping receiver is shadowed by its paired cable",
            Shadows(0x093A, 0xEB02, 0xE010) && Shadows(0x093A, 0xEB01, 0xE020) && Shadows(0x093A, 0xEB03, 0xE021)
            && Shadows(0x1915, 0xAE1C, 0xAE12) && Shadows(0x1915, 0xAC1C, 0xAC11));
    }
}
