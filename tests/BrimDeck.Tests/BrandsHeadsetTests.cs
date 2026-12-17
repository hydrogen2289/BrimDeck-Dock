using BrimDeck.Core;

// Headset brand families: non-overlap guard, Razer (2020/Nari/PA/Barracuda/Kraken/MTK/V3x/BlackShark V3), Sony (INZONE H5/H9 II/Buds, PULSE),
// Airoha RACE (Audeze/AKG/Skullcandy), SteelSeries (+ Pro Wireless/Nova Elite), Jabra, FIFINE/ATK (+ N9 serial)/AULA A9,
// XIBERIA, ASUS Strix Go, ASTRO (Gen 4 & 5), Lenovo, DARKRIM, EDIFIER, IQUNIX, EPOS (HID + GSP 370 serial), and MOONDROP GM01 Pro.
static class BrandsHeadsetTests
{
    private static HidShape Shape(int vendor, int product, int page, int usage = 1, int iface = -1, int input = 64, int output = 64, int feature = 0,
        byte[]? outputIds = null, byte[]? featureIds = null, string name = "")
        => BrandFamilyTests.Shape(vendor, product, page, usage, iface, input, output, feature, outputIds, featureIds, name);
    private static byte[] Hex(string hex, int length = 0)
    {
        var bytes = Convert.FromHexString(hex.Replace(" ", ""));
        return bytes.Length >= length ? bytes : BrandFamilies.Frame(length, bytes);
    }
    private static string[] Names(HidShape shape, string brand)
        => BrandFamilies.Find(shape) is { } found && found.Family.Brand == brand ? [.. found.Ways.Select(w => w.Name)] : [];
    private static bool Untaken(HidShape shape, string brand) => BrandFamilies.Find(shape) is not { } found || found.Family.Brand != brand;
    private static BatteryRead? Parse(HidShape shape, byte[] reply) => BrandFamilies.Find(shape)!.Value.Ways[0].Parse(reply);
    private static BrandWay Way(HidShape shape) => BrandFamilies.Find(shape)!.Value.Ways[0];
    private static bool Light(BrandWay way) => way.Attempts is >= 1 and <= 2 && way.TimeoutMs <= 1500;
    private static byte[] XorFrame(string head, byte xor) { var f = Hex(head, 64); f[62] = xor; return f; }
    private static byte Xor62(byte[] f) { byte x = 0; for (int i = 0; i < 62; i++) x ^= f[i]; return x; }
    private static byte[] With62(byte[] f, int from = 0, byte add = 0) { byte x = 0; for (int i = from; i < 62; i++) x ^= f[i]; f[62] = (byte)(x ^ add); return f; }

    public static void Run(Action<string, bool> check)
    {
        Existing(check);
        Razer(check);
        Sony(check);
        Airoha(check);
        SteelSeries(check);
        ActionsAndVendors(check);
        EposIqunixAndMoondrop(check);
    }

    // Safety guard: no product overlaps Razer/Headsets/SteelSeriesMice/Asus/Pushes core readers.
    private static void Existing(Action<string, bool> check)
    {
        int[] razer = [.. RazerHeadsets.Status2020, .. RazerHeadsets.Pa, RazerHeadsets.BarracudaPro, .. RazerHeadsets.MtkModels.Select(m => m.Product), .. RazerHeadsets.V3x,
            .. RazerBlackSharkV3.Products];
        int[] steelseries = [0x12B3, 0x12B6, 0x12D7, 0x12D5, 0x220E, 0x2212, 0x2216, 0x2236, 0x2269, 0x226D, 0x2232, 0x2253, 0x230A, 0x2244, 0x2290];
        check("Headset brands: no product overlaps Razer, Headsets, SteelSeriesMice, Asus or Pushes core readers",
            razer.All(p => BrimDeck.Core.Razer.Find(p) is null)
            && steelseries.All(p => Headsets.Find(SteelSeriesHeadsets.Vendor, p) is null && SteelSeriesMice.Find(SteelSeriesHeadsets.Vendor, p) is null && SteelSeriesHeadsets.Find(p) is not null)
            && BrimDeck.Core.Asus.Find(AsusStrixGo.Vendor, AsusStrixGo.Dongle) is null && BrimDeck.Core.Asus.Find(AsusStrixGo.Vendor, AsusStrixGo.Cable) is null
            && new[] { SonyInzone.H5, SonyInzone.H9II }.All(p => Pushes.Find(SonyInzone.Vendor, p, 0xFF04, 1, -1, 64) is null)
            && Untaken(Shape(0x1038, 0x22A1, 0xFFC0, 1, 3, outputIds: [0]), "SteelSeries Headset")
            && Untaken(Shape(0x1038, 0x1838, 0xFFC0, 1, 3, outputIds: [0]), "SteelSeries Headset"));
    }

    private static void Razer(Action<string, bool> check)
    {
        const string brand = "Razer Headset";
        var status = Shape(0x1532, 0x0528, 0xFF00, 1, feature: 64, featureIds: [0xFF]);
        var off = Hex("FF 01 00 FE 12 04 1F 08 05 05 03 09 10 88 50", 64);
        var reads = RazerHeadsets.StatusReads();
        var late = RazerHeadsets.StatusReads();
        check("Razer headsets 2020/Nari: 0xFF00 64B feature, steps/charging/0mV asleep, and stale 2nd-try asleep",
            Names(status, brand).SequenceEqual(["razer-headset.status"])
            && Names(Shape(0x1532, 0x051C, 0x00FF, 1, feature: 64, featureIds: [0xFF]), brand).SequenceEqual(["razer-headset.status"])
            && Untaken(Shape(0x1532, 0x0528, 0x000C, 1, feature: 64, featureIds: [0xFF]), brand)
            && Untaken(Shape(0x1532, 0x00B7, 0xFF00, 1, feature: 91, featureIds: [0]), brand)
            && Way(status) is { GapMs: >= 100, Attempts: 2 } sw && sw.Request.AsSpan(0, 9).SequenceEqual(Hex("FF 0A 00 FD 04 12 F1 02 05"))
            && RazerHeadsets.StatusBattery(Hex("FF 0F 05 FE 12 04 1F 08 05 03 05 01 0E C0 50", 64)) == new BatteryRead(80, Accuracy: BatteryAccuracy.Steps)
            && RazerHeadsets.StatusBattery(Hex("FF 0F 05 FE 12 04 1F 08 05 05 03 09 10 80 50", 64)) == new BatteryRead(null, Charging: true)
            && RazerHeadsets.StatusBattery(Hex("FF 0F 05 FE 12 04 1F 08 05 03 05 01 00 00 00", 64)) == new BatteryRead(null, Asleep: true)
            && RazerHeadsets.StatusBattery(RazerHeadsets.StatusRequest()) is null
            && reads(off) is null && reads(off) == new BatteryRead(null, Asleep: true)
            && late(off) is null && late(Hex("FF 0F 05 FE 12 04 1F 08 05 03 05 01 0E C0 50", 64)) == new BatteryRead(80, Accuracy: BatteryAccuracy.Steps));

        var paShape = Shape(0x1532, 0x0555, 0xFF00, 1, 3, outputIds: [0x02]);
        var pa = Way(paShape);
        var bc = Way(Shape(0x1532, 0x053A, 0xFF00, 0, outputIds: [0x01]));
        var paCharge = new byte[64]; paCharge[0] = 0x02; paCharge[2] = 0x50; paCharge[3] = 0x49; paCharge[12] = 0x2A; paCharge[13] = 0x01; paCharge[14] = 0x01; paCharge[15] = 0x01;
        var bcCharge = new byte[64]; bcCharge[0] = 0x01; bcCharge[3] = 0x50; bcCharge[4] = 0x49; bcCharge[13] = 0x2A; bcCharge[14] = 0x01; bcCharge[15] = 0x01; bcCharge[16] = 0x00;
        check("Razer headsets PA & Barracuda Pro: remote-mode before/after, level (0x21) and charging (0x2A) parsing",
            Names(paShape, brand).SequenceEqual(["razer-headset.pa"]) && pa.Before.Count == 2 && pa.After.Count == 1 && pa.Then is { } t && t[10] == 0x2A
            && RazerHeadsets.PaBattery(Hex("02 0E 50 49 08 CE 92 DE 05 00 04 00 21 01 01 4F", 64)) == new BatteryRead(79)
            && RazerHeadsets.PaBattery(pa.Request) is null && RazerHeadsets.PaCharging(paCharge) == true
            && Names(Shape(0x1532, 0x053A, 0xFF00, 0, outputIds: [0x01]), brand).SequenceEqual(["razer-headset.barracuda"])
            && bc.Before.Count == 1 && bc.After.Count == 1
            && RazerHeadsets.BarracudaBattery(Hex("01 80 0A 50 49 08 00 00 00 00 00 00 00 21 01 01 37", 64)) == new BatteryRead(55)
            && RazerHeadsets.BarracudaCharging(bcCharge) == false
            && Untaken(Shape(0x1532, 0x0552, 0xFF00, 1, outputIds: [0x01]), brand));
        var paLevelReply = (byte[])paCharge.Clone(); paLevelReply[12] = 0x21; paLevelReply[15] = 79;
        check("Razer PA and Barracuda Pro: the exact query and remote-mode frames; charging answers, a level over 100 and the frames read back are not levels",
            pa.Request.AsSpan(0, 11).SequenceEqual(Hex("02 80 08 00 00 50 41 08 00 03 21")) && pa.Request.Skip(11).All(b => b == 0)
            && pa.Before.All(frame => frame.AsSpan(0, 12).SequenceEqual(Hex("02 80 07 00 00 50 41 0E 00 02 E1 01")))
            && pa.After[0].AsSpan(0, 12).SequenceEqual(Hex("02 80 07 00 00 50 41 0E 00 02 E1 00"))
            && RazerHeadsets.PaBattery(Hex("02 0E 50 49 08 CF B6 E0 05 00 04 00 2A 01 01 00", 64)) is null
            && RazerHeadsets.PaBattery(Hex("02 0E 50 49 08 CE 92 DE 05 00 04 00 21 01 01 C8", 64)) is null
            && RazerHeadsets.PaBattery(pa.Before[0]) is null && RazerHeadsets.PaCharging(paLevelReply) is null
            && bc.Request.AsSpan(0, 9).SequenceEqual(Hex("01 80 08 50 41 08 08 03 21"))
            && bc.Before.Single().AsSpan(0, 10).SequenceEqual(Hex("01 80 07 50 41 0E 08 02 E1 01"))
            && bc.After.Single().AsSpan(0, 10).SequenceEqual(Hex("01 80 07 50 41 0E 08 02 E1 00"))
            && RazerHeadsets.BarracudaBattery(Hex("01 80 0A 50 49 08 00 00 00 00 00 00 00 21 02 01 37", 64)) == new BatteryRead(55)
            && RazerHeadsets.BarracudaBattery(Hex("01 80 0A 50 49 08 00 00 00 00 00 00 00 2A 01 01 01", 64)) is null
            && RazerHeadsets.BarracudaBattery(bc.Request) is null);

        var v3Dongle = Shape(0x1532, 0x057A, 0xFF14, 1, 5, outputIds: [0x02], name: "BlackShark V3 HID");
        var v3Way = Way(v3Dongle);
        var v3Push = XorFrame("02 02 60 00 00 00 05 00 00 80 21 02 01 60", 0); v3Push[62] = Xor62(v3Push);
        var v3NotReady = XorFrame("02 02 60 00 00 00 05 00 00 80 21 01 01 FF", 0); v3NotReady[62] = Xor62(v3NotReady);
        check("Razer headsets Kraken/MTK, BlackShark V3 X (Feature 0x07) and BlackShark V3 (5-min interval, XOR)",
            Names(Shape(0x1532, 0x056C, 0xFF14, 1, 5, outputIds: [0x02]), brand).SequenceEqual(["razer-headset.kraken"])
            && Names(Shape(0x1532, 0x0565, 0xFF14, 1, outputIds: [0x02]), brand).SequenceEqual(["razer-headset.kraken"])
            && RazerHeadsets.KrakenBattery(XorFrame("02 02 60 00 00 00 05 00 80 80 21 01 01 3F", 0x79)) == new BatteryRead(63)
            && RazerHeadsets.KrakenBattery(XorFrame("02 02 60 00 00 00 05 00 80 80 21 01 01 3F", 0x78)) is null
            && RazerHeadsets.MtkBattery(XorFrame("02 02 60 00 00 00 05 00 80 00 21 01 01 4E", 0x8A), 0x00) == new BatteryRead(78)
            && RazerHeadsets.MtkCharging(XorFrame("02 02 60 00 00 00 05 00 80 00 2A 01 01 01", 0xCE), 0x00) == true
            && Names(Shape(0x1532, 0x057D, 0xFF00, 1, feature: 64, featureIds: [0x07]), brand).SequenceEqual(["razer-headset.v3x"])
            && Names(Shape(0x1532, 0x1021, 0xFF00, 1, feature: 64, featureIds: [0x07]), brand).SequenceEqual(["razer-headset.v3x"])
            && RazerHeadsets.V3xBattery(XorFrame("07 00 03 00 00 00 02 07 80 00 5C", 0xD9)) == new BatteryRead(92)
            && RazerHeadsets.V3xBattery(XorFrame("07 00 03 00 00 00 02 07 80 00 5C", 0xD8)) is null && RazerHeadsets.V3xBattery(RazerHeadsets.V3xRequest()) is null
            && Names(v3Dongle, "Razer BlackShark V3").SequenceEqual(["blackshark-v3.battery"])
            && Names(Shape(0x1532, 0x0577, 0xFF14, 1, 5, outputIds: [0x02]), "Razer BlackShark V3").SequenceEqual(["blackshark-v3.battery"])
            && Untaken(Shape(0x1532, 0x057A, 0xFF13, 1, 5, outputIds: [0x02]), "Razer BlackShark V3")
            && v3Way is { Before.Count: 3, Attempts: 1, MinIntervalMs: 300_000 }
            && RazerBlackSharkV3.Level(XorFrame("02 02 60 00 00 00 05 00 00 80 21 01 01 61", 0xA5)) == new BatteryRead(97)
            && RazerBlackSharkV3.Level(v3Push) == new BatteryRead(96) && RazerBlackSharkV3.Level(v3NotReady) is null
            && RazerBlackSharkV3.Level(RazerBlackSharkV3.Frame(0x21)) is null);

        // BrimDeck #475: the BlackShark V3 Pro for PlayStation's dongle (101B) on 0xFF14 usage 1, interface 5; its cable (101C)
        // and every other cable asked with transport 00 first, then as a dongle; the PlayStation and Xbox models named.
        var psDongle = Shape(0x1532, 0x101B, 0xFF14, 1, 5, outputIds: [0x02], name: "BlackShark V3 Pro PS HID");
        var psCable = Shape(0x1532, 0x101C, 0xFF14, 1, 5, outputIds: [0x02]);
        var cableWay = Way(psCable);
        var display = (int product) => BrandFamilies.Find(Shape(0x1532, product, 0xFF14, 1, 5, outputIds: [0x02]))!.Value.Family.DisplayName(Shape(0x1532, product, 0xFF14, 1, 5, outputIds: [0x02]));
        check("Razer BlackShark V3 family: PlayStation and Xbox ids, cable read with transport 00 first, names and cable-wins pairs",
            Names(psDongle, "Razer BlackShark V3").SequenceEqual(["blackshark-v3.battery"])
            && Way(psDongle) is { Before.Count: 3, Attempts: 1, MinIntervalMs: 300_000 }
            && Way(psDongle).Request.AsSpan(0, 13).SequenceEqual(Hex("02 00 60 00 00 00 04 00 00 80 21 00 00")) && Way(psDongle).Request[62] == 0xC7
            && Way(psDongle).Before.Select(f => Convert.ToHexString(f, 0, 13) + f[62].ToString("X2")).SequenceEqual(
                ["02006000000004000000020000" + "64", "020060000000040000002A0000" + "4C", "020060000000040000802A0000" + "CC"])
            && Way(psDongle).Request.Skip(13).Take(49).All(b => b == 0) && Way(psDongle).Before.All(f => f.Length == 64 && f.Skip(13).Take(49).All(b => b == 0))
            && new[] { 0x0579, 0x0576, 0x101C, 0x0A4E, 0x101F, 0x0A51 }.All(p => Names(Shape(0x1532, p, 0xFF14, 1, 5, outputIds: [0x02]), "Razer BlackShark V3")
                .SequenceEqual(["blackshark-v3.cable", "blackshark-v3.battery"]))
            && new[] { 0x057A, 0x0577, 0x101B, 0x0A55, 0x101E, 0x0A58 }.All(p => Names(Shape(0x1532, p, 0xFF14, 1, 5, outputIds: [0x02]), "Razer BlackShark V3")
                .SequenceEqual(["blackshark-v3.battery"]))
            && cableWay is { Before.Count: 0, Attempts: 1, MinIntervalMs: 300_000 }
            && cableWay.Request.AsSpan(0, 13).SequenceEqual(Hex("02 00 60 00 00 00 04 00 00 00 21 00 00")) && cableWay.Request[62] == Xor62(cableWay.Request)
            && RazerBlackSharkV3.Level(XorFrame("02 02 60 00 00 00 05 00 00 00 21 01 01 4B", 0)) is null
            && RazerBlackSharkV3.Level(With62(XorFrame("02 02 60 00 00 00 05 00 00 00 21 01 01 4B", 0))) == new BatteryRead(75)
            && RazerBlackSharkV3.Level(With62(XorFrame("02 02 60 00 00 00 05 00 80 00 21 01 01 4B", 0), from: 1)) == new BatteryRead(75)
            && RazerBlackSharkV3.Level(With62(XorFrame("02 02 60 00 00 00 05 00 80 00 21 01 01 4B", 0), from: 1, add: 1)) is null
            && RazerBlackSharkV3.Models.All(m => Dongles.CableWins.Contains((Devices.Hardware(0x1532, m.Dongle), Devices.Hardware(0x1532, m.Cable))))
            && Untaken(Shape(0x1532, 0x101B, 0xFF13, 1, 5, outputIds: [0x02]), "Razer BlackShark V3")
            && Untaken(Shape(0x1532, 0x101B, 0xFF14, 1, 3, outputIds: [0x02]), "Razer BlackShark V3")
            && display(0x101B) == "Razer BlackShark V3 Pro for PlayStation" && display(0x101C) == "Razer BlackShark V3 Pro for PlayStation"
            && display(0x0A55) == "Razer BlackShark V3 Pro for Xbox" && display(0x101F) == "Razer BlackShark V3 for PlayStation"
            && display(0x0A51) == "Razer BlackShark V3 for Xbox" && display(0x0577) == "Razer BlackShark V3 Pro" && display(0x0579) == "Razer BlackShark V3"
            && Dongles.CableWins.Contains((Devices.Hardware(0x1532, 0x101B), Devices.Hardware(0x1532, 0x101C)))
            && Dongles.CableWins.Contains((Devices.Hardware(0x1532, 0x0577), Devices.Hardware(0x1532, 0x0576)))
            && !BrimDeck.Core.Razer.Unlisted(0x101B, "BlackShark V3 Pro PS HID") && !BrimDeck.Core.Razer.Unlisted(0x0A55, "Razer BlackShark V3 Pro for Xbox"));
    }

    private static void Sony(Action<string, bool> check)
    {
        static byte[] Hci(params byte[] payload)
        {
            var r = new byte[64];
            int length = 12 + payload.Length;
            r[0] = 0x02; r[1] = (byte)length; r[2] = 0x04; r[3] = 0xFF; r[4] = (byte)(length - 3);
            new byte[] { 0x00, 0x96, 0xC3, 0x14, 0x04, 0x10, 0x02, 0x00 }.CopyTo(r, 5);
            payload.CopyTo(r, 13);
            int sum = 0; for (int i = 5; i <= length; i++) sum += r[i];
            r[length + 1] = (byte)sum;
            return r;
        }
        var h5Ok = Hci(0x00, 0x50);
        var h5Bad = (byte[])h5Ok.Clone(); h5Bad[15]++;
        var buds = Shape(0x054C, 0x0EC2, 0xFF04, 1, outputIds: [0x02]);
        check("Sony INZONE (H5, H9 II, Buds): 0xFF04 matching, HCI checksum, 3-part Buds & FF/asleep handling",
            Names(Shape(0x054C, 0x0EBF, 0xFF04, 2, 0, outputIds: [0x02]), "Sony INZONE").SequenceEqual(["inzone.battery"])
            && Names(Shape(0x054C, 0x0EBF, 0xFF04, 1, 0, outputIds: [0x02]), "Sony INZONE").SequenceEqual(["inzone.battery"])
            && Names(Shape(0x054C, 0x0FA8, 0x04FF, 1, 5, outputIds: [0x02]), "Sony INZONE").SequenceEqual(["inzone.battery"])
            && Untaken(Shape(0x054C, 0x0CE6, 0xFF04, 1, outputIds: [0x02]), "Sony INZONE")
            && SonyInzone.Request().SequenceEqual(Hex("02 0C 01 00 FC 08 96 C3 41 04 01 02 00 A1"))
            && SonyInzone.Battery(h5Ok) == new BatteryRead(80) && SonyInzone.Battery(Hci(0x01, 0x32)) == new BatteryRead(50, true)
            && SonyInzone.Battery(Hci(0x00, 0xFF)) == new BatteryRead(null, Asleep: true) && SonyInzone.Battery(h5Bad) is null
            && Names(buds, "Sony INZONE").SequenceEqual(["inzone.buds"]) && BrandFamilies.Find(buds)!.Value.Family.Kind(buds) == DeviceKind.Earbuds
            && SonyInzone.BudsBattery(Hci(0x00, 100, 0x01, 100, 0x00, 97)) is { Percent: 100, Charging: true, Parts: [
                PartBattery { Part: BatteryPart.Left, Percent: 100, Charging: false },
                PartBattery { Part: BatteryPart.Right, Percent: 100, Charging: true },
                PartBattery { Part: BatteryPart.Case, Percent: 97, Charging: false }] }
            && SonyInzone.BudsBattery(Hci(0x00, 0xFF, 0x00, 100, 0x00, 80)) is { Percent: 100, Parts: [{ Percent: null }, { Percent: 100 }, { Percent: 80 }] }
            && SonyInzone.BudsBattery(Hci(0x00, 0xFF, 0x00, 0xFF, 0x00, 80)) is { Percent: null, Asleep: true }
            && SonyInzone.BudsBattery(Hci(0x00, 100)) is null);

        var rx = Shape(0x054C, 0x0ECC, 0xFF01, 0x20, -1, 64, 0, 64, featureIds: [0xB0]);
        var usbCase = Shape(0x054C, 0x0ED0, 0xFF13, 1, -1, 64, 62, 64, outputIds: [0x06], featureIds: [0xB0], name: "PULSE Explore");
        static byte[] B0(byte model, byte levels, byte flags, byte link) { var r = Hex("B0 50 01", 64); r[29] = 0x11; r[30] = model; r[39] = link; r[55] = levels; r[56] = flags; return r; }
        var elite = B0(0x00, 0xDD, 0xFF, 1); elite[29] = 0x12;
        check("Sony PULSE Explore: FeatureGet 0xB0 receiver & USB case, step parsing, asleep and wrong-model rejection",
            Names(rx, "Sony PULSE").SequenceEqual(["pulse.receiver"]) && Names(usbCase, "Sony PULSE").SequenceEqual(["pulse.case"])
            && Way(rx) is { Transport: WayTransport.FeatureGet, FeatureLength: 64 } && Light(Way(rx))
            && Untaken(Shape(0x054C, 0x0ED0, 0xFF13, 1, -1, 64, 62, 64, featureIds: [0xB0], name: "Other"), "Sony PULSE")
            && SonyPulse.Wireless(B0(0x00, 0xDD, 0xFF, 1)) == new BatteryRead(87, Accuracy: BatteryAccuracy.Steps)
            && SonyPulse.Wireless(B0(0x00, 0xDF, 0x5F, 1)) == new BatteryRead(100, Accuracy: BatteryAccuracy.Steps)
            && SonyPulse.Wireless(B0(0x00, 0xDE, 0x0F, 0)) == new BatteryRead(null, Asleep: true)
            && SonyPulse.Usb(B0(0x01, 0xBF, 0x3F, 0)) == new BatteryRead(73, Charging: true, Accuracy: BatteryAccuracy.Steps)
            && SonyPulse.Usb(B0(0x01, 0xBF, 0x0F, 0)) == new BatteryRead(null, Asleep: true)
            && SonyPulse.Wireless(elite) is null && SonyPulse.Wireless(B0(0x01, 0xDD, 0xFF, 1)) is null);
    }

    private static void Airoha(Action<string, bool> check)
    {
        static HidShape Race(int v, int p, int page = 0xFF13, int usage = 1, int iface = -1, string name = "")
            => Shape(v, p, page, usage, iface, 62, 62, outputIds: [0x06], name: name);
        var plyr = Hex("07 10 80 05 5B 03 00 D6 0C 00 05 5D 05 00 D6 0C 00 00 46 00 00 00 00 FF 00 00 00 00 00 01 00", 62);
        var run = Hex("07 19 80 05 5B 03 00 D6 0C 00 05 5D 05 00 D6 0C 00 00 63 05 5D 05 00 D6 0C 00 00 61", 62);
        var oldOnly = Hex("07 10 80 05 5D 05 00 D6 0C 00 00 50 05 5B 03 00 D6 0C 00", 62);
        var refusedAck = Hex("07 10 80 05 5B 03 00 D6 0C 01 05 5D 05 00 D6 0C 00 00 46", 62);
        var ackStale = Hex("07 07 80 05 5B 03 00 D6 0C 00 05 5D 05 00 D6 0C 00 00 41", 62);
        check("Airoha RACE (Audeze Maxwell, AKG N9 Hybrid, Skullcandy PLYR): unlinked Dongle guard, JBL exclusion, OutputGetInput and stale/refusal rejection",
            Names(Race(0x3329, 0x4B19, name: "Audeze Maxwell HID"), "Audeze").SequenceEqual(["audeze.race"])
            && BrandFamilies.Find(Race(0x3329, 0x4B19, name: "Audeze Maxwell Dongle")) is { Family.Brand: "Audeze", Ways.Count: 0 }
            && Names(Race(0x3329, 0x4B1A, name: "Audeze Maxwell Dongle"), "Audeze").SequenceEqual(["audeze.race"])
            && Names(Race(0x0ECB, 0x20D9, iface: 3), "AKG").SequenceEqual(["akg.race"]) && BrandFamilies.Find(Race(0x0ECB, 0x2088, iface: 3)) is null
            && Names(Race(0x34F0, 0x3210, iface: 5, name: "PLYR Dongle Chat"), "Skullcandy").SequenceEqual(["skullcandy.race"])
            && Way(Race(0x34F0, 0x3210)) is { Transport: WayTransport.OutputGetInput, ReplyId: 0x07 } w && Light(w)
            && AirohaRace.Battery(plyr) == new BatteryRead(70) && AirohaRace.Battery(run) == new BatteryRead(97)
            && Way(Race(0x3329, 0x4B1A, name: "Audeze Maxwell Headset")).Parse(plyr) == new BatteryRead(70, true)
            && AirohaRace.Battery(oldOnly) is null && AirohaRace.Battery(refusedAck) is null && AirohaRace.Battery(ackStale) is null
            && AirohaRace.Battery(AirohaRace.Request()) is null);
    }

    private static void SteelSeries(Action<string, bool> check)
    {
        const string brand = "SteelSeries Headset";
        var arctis1 = Shape(0x1038, 0x12B3, 0xFF43, 0x0202, 3, outputIds: [0x06]);
        var plus = Shape(0x1038, 0x220E, 0xFFC0, 1, 3, outputIds: [0]);
        var nova5 = Shape(0x1038, 0x2232, 0xFFC0, 1, 3, outputIds: [0]);
        var buds = Shape(0x1038, 0x230A, 0xFFC0, 1, 3, outputIds: [0]);
        var elite = Shape(0x1038, 0x2244, 0xFFC0, 1, 3, outputIds: [0x01]);
        var omni = Shape(0x1038, 0x2290, 0xFFC0, 1, 3, outputIds: [0x01]);
        var proWl = Shape(0x1038, 0x1290, 0xFF00, 1, 0, 32, 31, outputIds: [0x40, 0x41]);
        var proWay = Way(proWl);
        string? SteelBrand(HidShape s) => BrandFamilies.Find(s) is { } f && f.Ways.Count > 0 ? f.Family.Brand : null;
        check("Arctis Pro Wireless: other interfaces, usage pages, shorter output reports and report ids are not asked; not a Headsets model; 25 % a step, over 4 none",
            SteelBrand(proWl with { Interface = -1 }) == brand && SteelBrand(proWl with { UsagePage = 0xFFC0 }) == brand
            && SteelBrand(proWl with { Interface = 3 }) is null && SteelBrand(proWl with { Interface = 5 }) is null
            && SteelBrand(proWl with { UsagePage = 0x000C }) is null && SteelBrand(proWl with { UsagePage = 0x00FF }) is null
            && SteelBrand(proWl with { OutputLength = 30 }) is null && SteelBrand(Shape(0x1038, 0x1290, 0xFF00, 1, 0, 32, 31, outputIds: [0x06])) is null
            && Headsets.Find(0x1038, 0x1290) is null
            && proWay.Parse(Hex("00", 31)) == new BatteryRead(0, Accuracy: BatteryAccuracy.Steps) && proWay.Parse(Hex("01", 31)) == new BatteryRead(25, Accuracy: BatteryAccuracy.Steps)
            && proWay.Parse(Hex("04 01", 31)) == new BatteryRead(100, Accuracy: BatteryAccuracy.Steps) && proWay.Parse(Hex("05", 31)) is null);
        check("SteelSeries headsets (Arctis 1/Plus/Nova 5/Buds/Elite/Omni & Pro Wireless): collections, layouts, asleep and Pro Wireless gate",
            Names(arctis1, brand).SequenceEqual(["steelseries-headset.arctis1"]) && Names(nova5, brand).SequenceEqual(["steelseries-headset.status"])
            && Names(elite, brand).SequenceEqual(["steelseries-headset.status1"]) && BrandFamilies.Find(buds)!.Value.Family.Kind(buds) == DeviceKind.Earbuds
            && Parse(arctis1, Hex("06 12 00 50", 8)) == new BatteryRead(80) && Parse(arctis1, Hex("06 12 01 50", 8)) == new BatteryRead(null, Asleep: true)
            && Parse(plus, Hex("B0 00 03 01", 64)) == new BatteryRead(75, true, Accuracy: BatteryAccuracy.Steps)
            && Parse(nova5, Hex("B0 03 00 40 01", 64)) == new BatteryRead(64, true) && Parse(nova5, Hex("B0 02 00 40 00", 64)) == new BatteryRead(null, Asleep: true)
            && Parse(buds, Hex("B0 00 00 03 03 50 46", 64)) == new BatteryRead(70) && Parse(buds, Hex("B0 00 00 02 02 00 00", 64)) == new BatteryRead(null, Asleep: true)
            && Parse(elite, Hex("01 B0 00 00 01 00 1F 64", 64)) == new BatteryRead(31)
            && Parse(elite, Hex("01 B0 00 00 01 00 00 00 00 00 00 00 00 00 08", 64)) == new BatteryRead(null, Asleep: true)
            && Parse(elite, Hex("01 B0 00 00 01 00 1F 64 00 00 00 00 00 00 02", 64)) == new BatteryRead(31, true)
            && Parse(omni, Hex("01 B0 00 00 00 00 5D 00 00 00 00 00 00 00 00 02", 64)) == new BatteryRead(93, true)
            && Parse(nova5, Hex("B0", 64)) is null && Parse(elite, Hex("01 B0", 64)) is null
            && Names(proWl, brand).SequenceEqual(["steelseries-headset.pro-wireless"]) && Untaken(proWl with { Interface = 3 }, brand)
            && proWay.Gate!.SequenceEqual(Hex("41 AA", 31)) && proWay.Request.SequenceEqual(Hex("40 AA", 31)) && proWay.StripZero
            && proWay.Gated!(Hex("04", 31)) == true && proWay.Gated(Hex("02", 31)) == false && proWay.Gated(Hex("41 AA", 31)) is null
            && proWay.Parse(Hex("03", 31)) == new BatteryRead(75, Accuracy: BatteryAccuracy.Steps) && proWay.Parse(Hex("05", 31)) is null);
    }

    private static void ActionsAndVendors(Action<string, bool> check)
    {
        // Jabra, FIFINE / ATK Headset (+ N9 Pro/Ultra serial) / AULA A9, XIBERIA headset.
        var atkShape = Shape(0x373B, 0x1262, 0xFF90, 1, -1, 22, 64, outputIds: [0x55]);
        var aulaA9 = Shape(0x38A6, 0x001D, 0xFF90, 1, outputIds: [0x55], name: "AULA-A9");
        check("Jabra, FIFINE/ATK (+ N9 serial), AULA A9 & XIBERIA headset protocols",
            Names(Shape(0x0B0E, 0x24C7, 0xFF00, 1, 3, outputIds: [0x05]), "Jabra").SequenceEqual(["jabra.dongle", "jabra.usb"])
            && Names(Shape(0x0B0E, 0x2519, 0xFF00, 1, 3, outputIds: [0x05]), "Jabra").SequenceEqual(["jabra.usb", "jabra.dongle"])
            && BrimDeck.Core.Jabra.Battery(0x04)(Hex("05 00 04 20 C8 12 02 04 15", 64)) == new BatteryRead(21)
            && BrimDeck.Core.Jabra.Battery(0x04)(Hex("05 00 04 20 C6 FE F3", 64)) == new BatteryRead(null, Asleep: true)
            && BrimDeck.Core.Jabra.Battery(0x08)(Hex("05 00 08 20 C6 FE F3", 64)) is null
            && Names(Shape(0x3142, 0x00C3, 0xFF90, 1, 0, outputIds: [0x55]), "FIFINE").SequenceEqual(["fifine.state"])
            && Names(atkShape, "ATK Headset").SequenceEqual(["atk-headset.state"]) && Untaken(atkShape with { InputLength = 21 }, "ATK Headset")
            && Untaken(atkShape with { UsagePage = 0xFF82 }, "ATK Headset")
            && AtkHeadsets.StateBattery(Hex("55 65 64 02 02 00 00 04", 64)) == new BatteryRead(100)
            && AtkHeadsets.StateBattery(Hex("55 65 63 04", 64)) == new BatteryRead(99)
            && AtkHeadsets.StateBattery(Hex("55 0A 01", 64)) == new BatteryRead(null, Asleep: true) && AtkHeadsets.StateBattery(Hex("55 0A 00", 64)) is null
            && Fifine.Battery(Hex("55 65 63 04", 64)) == new BatteryRead(100) && Fifine.Battery(Hex("55 0A 00 00", 64)) == new BatteryRead(null, Asleep: true)
            && Dongles.Find(0x373B, 0x11CB, 0x000C, "", 0, -1, 1, 2, 0) == Dongles.Protocol.AtkSerial
            && AtkHeadsets.SerialBattery(Hex("03 00 03 00 D7", 64)) == new BatteryRead(87, true) && AtkHeadsets.SerialBattery(AtkHeadsets.SerialRequest()) is null
            && Names(aulaA9, "AULA headset").SequenceEqual(["aula.a9"]) && Untaken(aulaA9 with { Name = "AULA G9" }, "AULA headset")
            && AulaMice.AulaA9(Hex("55 65 63 04", 64)) == new BatteryRead(99, true) && AulaMice.AulaA9(Hex("55 65 50 1A", 64)) == new BatteryRead(null, Asleep: true)
            && Names(Shape(0x36F9, 0xF008, 0xFF90, 1, outputIds: [0x55]), "XIBERIA").SequenceEqual(["xiberia.battery"])
            // Index 01 is the headset (Voltide's T7: 55 65 01 25, 37 %); index 00 is the receiver's constant 100, no reading.
            && BrimDeck.Core.Xiberia.Request()[..4].SequenceEqual(Hex("55 65 01 00", 4))
            && BrimDeck.Core.Xiberia.Battery(Hex("55 65 01 25", 64)) == new BatteryRead(37) && BrimDeck.Core.Xiberia.Battery(Hex("55 65 01 00", 64)) is null
            && BrimDeck.Core.Xiberia.Battery(Hex("55 65 00 64", 64)) is null);

        // ASUS Strix Go 2.4, ASTRO Gen 4 & Gen 5, Lenovo VoIP, DARKRIM, EDIFIER Halo Space.
        var strixDongle = Shape(0x0B05, 0x18D6, 0xFF00, 1, 0, feature: 64, featureIds: [0xFF]);
        var strixCable = strixDongle with { Product = 0x18D7 };
        static byte[] StrixReply(int mv, byte state) { var f = Hex("FF 1B", 64); f[9] = state; f[11] = (byte)mv; f[12] = (byte)(mv >> 8); return f; }
        var astro4 = Shape(0x9886, 0x002C, 0xFF32, 0x74, 6, outputIds: [0x02]);
        var astro5 = Shape(0x046D, 0x0B1C, 0xFF32, 0x74, 8, outputIds: [0x02]);
        var darkrim = Shape(0x3654, 0x6901, 0xFF02, 2, 3, 65, 65, outputIds: [0]);
        static byte[] DarkrimNotice(params byte[] payload)
        {
            var f = new byte[64];
            new byte[] { 0xFE, 0x00, 0x11, 0x00, 0x03, 0x00, 0x00, (byte)payload.Length, 0x00 }.CopyTo(f, 0);
            payload.CopyTo(f, 9);
            ushort sum = BrimDeck.Core.Darkrim.Crc16(f.AsSpan(0, 9 + payload.Length));
            f[9 + payload.Length] = (byte)(sum >> 8); f[10 + payload.Length] = (byte)sum;
            return f;
        }
        check("ASUS Strix Go, ASTRO Gen 4 & 5, Lenovo VoIP, DARKRIM (CRC16 + stand-aside) and EDIFIER Halo Space",
            Parse(strixDongle, StrixReply(3831, 0x03)) == new BatteryRead(75, Accuracy: BatteryAccuracy.Voltage)
            && Parse(strixDongle, StrixReply(3897, 0x0A)) == new BatteryRead(50, true, Accuracy: BatteryAccuracy.Voltage)
            && Parse(strixCable, StrixReply(4077, 0x03)) == new BatteryRead(75, true, Accuracy: BatteryAccuracy.Voltage)
            && Parse(strixDongle, Hex("FF", 64)) == new BatteryRead(null, Asleep: true) && Parse(strixDongle, Hex("FF FF AA", 64)) is null
            && Names(astro5, "ASTRO").SequenceEqual(["astro.battery"]) && Untaken(Shape(0x046D, 0x0B1C, 0xFF00, 1, outputIds: [0x02]), "ASTRO")
            && AstroA50.Battery(Hex("02 0C 06 00 06 00 4B 4B 01", 64)) == new BatteryRead(75, true) && AstroA50.Battery(Hex("02 0C 03 00 06 0C", 64)) is null
            && Names(astro4, "ASTRO A50 Gen 4").SequenceEqual(["astro.gen4"]) && Way(astro4).Gate!.SequenceEqual(Hex("02 54", 64))
            && AstroA50Gen4.Linked(Hex("02 02 01 03", 64)) == true && AstroA50Gen4.Linked(Hex("02 02 01 01", 64)) == false
            && AstroA50Gen4.Level(Hex("02 02 01 E4", 64)) == new BatteryRead(100, true) && AstroA50Gen4.Level(Hex("02 02 01 00", 64)) is null
            && Names(Shape(0x17EF, 0xA07D, 0xFF07, 0x0222, 3, 61, 0, 61, featureIds: [0x24]), "Lenovo Headset").SequenceEqual(["lenovo-headset.status"])
            && LenovoHeadsets.Battery(Hex("27 01 00 00 00 00 00 40", 61)) == new BatteryRead(64) && LenovoHeadsets.Battery(Hex("27 01 01", 61)) == new BatteryRead(null, Asleep: true)
            && Names(darkrim, "DARKRIM").SequenceEqual(["darkrim.basicinfo"]) && BrandFamilies.Find(darkrim)!.Value.Family.StandAsideFor.Contains("DARKRIM.exe")
            && BrimDeck.Core.Darkrim.Battery(Hex("FE 00 11 00 03 00 00 03 00 01 01 5A 98 B4", 64)) == new BatteryRead(90)
            && BrimDeck.Core.Darkrim.Battery(Hex("FE 00 11 00 03 00 00 03 00 01 01 5A 98 B5", 64)) is null
            && BrimDeck.Core.Darkrim.Battery(DarkrimNotice(0x01, 0x03, 0xD0, 0x46, 0x64)) == new BatteryRead(70, true)
            && BrimDeck.Core.Darkrim.Battery(DarkrimNotice(0x01, 0x03, 0x00, 0x00, 0x00)) == new BatteryRead(null, Asleep: true)
            && Names(Shape(0x2D99, 0xE049, 0xFF14, 1, 4, outputIds: [0x2E]), "EDIFIER").SequenceEqual(["edifier.battery"])
            && BrimDeck.Core.Edifier.Battery(Hex("2F BB EC D0 00 01 86 FE 5A A3 A1 A5", 64)) == new BatteryRead(35)
            && BrimDeck.Core.Edifier.Battery(Hex("2F BB EC D0 00 01 86 FD", 64)) is null);
    }

    private static void EposIqunixAndMoondrop(Action<string, bool> check)
    {
        HidShape EposVendor(int p, int page = 0xFFFF, int output = 107) => Shape(0x1395, p, page, 1, 3, 107, output, outputIds: [0x01]);
        var eposDevice = BrimDeck.Core.Epos.Battery(BrimDeck.Core.Epos.Device, steps: true);
        var eposHeadset = BrimDeck.Core.Epos.Battery(BrimDeck.Core.Epos.Headset);
        var eposAns = Hex("01 EB FE 01 00 04 00 04 00 06 00 00 00 12 00 03 00 3C 00", 107);
        eposAns[11] = BrimDeck.Core.Epos.Crc8(eposAns.AsSpan(13, 6));
        var iqunixHs = Shape(0x3869, 0x771A, 0xFF90, 1, 3, outputIds: [0x55]);
        var iqunixMs = Shape(0x3869, 0x7D68, 0xFF10, 1, 1, 65, 65, 65, featureIds: [0x00]);
        var gm01 = Shape(0x35D8, 0x0133, 0x000C, 1, outputIds: [0x4B, 0x54]) with { InputIds = new HashSet<byte> { 0x4B, 0x54 } };

        check("EPOS (HID CRC8 + GSP 370 serial + stand-aside), IQUNIX (headset & mouse) and MOONDROP GM01 Pro (0x000C exception)",
            Names(EposVendor(0x0303), "EPOS").SequenceEqual(["epos.headset"])
            && Names(EposVendor(0x009E), "EPOS").SequenceEqual(["epos.headset", "epos.device"])
            && Untaken(EposVendor(0x009A), "EPOS") && Untaken(EposVendor(0x8089), "EPOS")
            && eposDevice(Hex("01 EB FE 01 00 04 00 00 00 06 00 5F 00 12 00 03 00 28 00", 107)) == new BatteryRead(40, Accuracy: BatteryAccuracy.Steps)
            && eposHeadset(eposAns) == new BatteryRead(60)
            && eposHeadset(Hex("01 EB FE 01 00 04 00 01 00 04 00 A5 00 12 00 03 00", 107)) == new BatteryRead(null, Asleep: true)
            && eposDevice(Hex("01 EB FE 01 00 04 00 00 00 06 00 5F 00 12 00 03 00 29 00", 107)) is null
            && Dongles.Find(0x1395, 0x009A, 0x000C, "", 0, 3, 1) == Dongles.Protocol.EposSerial
            && BrimDeck.Core.Epos.SerialBattery(Hex("04 0E 05 01 9C FC 00 50"), out bool w1) == new BatteryRead(80) && w1
            && BrimDeck.Core.Epos.SerialBattery(Hex("04 0E 04 01 9C FC 0C"), out bool w2) == new BatteryRead(null, Asleep: true) && w2
            && BrimDeck.Core.Epos.SerialBattery(Hex("04 0E 05 01 9C FC 00"), out bool w3) is null && !w3
            && VendorSoftware.BrandOf(0x1395) == DeviceBrand.Epos && VendorSoftware.Running(["EPOSGamingSuiteService.exe"]).Contains(DeviceBrand.Epos)
            && Names(iqunixHs, "IQUNIX Headset").SequenceEqual(["iqunix.headset"]) && Names(iqunixMs, "IQUNIX Mouse").SequenceEqual(["iqunix.mouse"])
            && BrimDeck.Core.Iqunix.HeadsetBattery(Hex("55 65 32 03 00 00 01 1E", 64)) == new BatteryRead(50, true)
            && BrimDeck.Core.Iqunix.HeadsetBattery(Hex("55 65 FE", 64)) == new BatteryRead(null, Asleep: true)
            && BrimDeck.Core.Iqunix.MouseBattery(Hex("82 00 00 00 00 00 00 00 C1 01", 64)) == new BatteryRead(65, true)
            && Names(gm01, "MOONDROP").SequenceEqual(["moondrop.battery"]) && Untaken(gm01 with { InputIds = new HashSet<byte>() }, "MOONDROP")
            && Moondrop.Battery(Hex("4B 80 27 06 00 00 00 00 01 32", 64)) == new BatteryRead(50)
            && Moondrop.Battery(Hex("4B 80 27 06 00 00 00 00 00 32", 64)) is null);
    }
}
