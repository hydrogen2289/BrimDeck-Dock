namespace BrimDeck.Core;

[BrandFamilies]
public static class AjazzDevices
{
    // ajazz.yjx2012.com's protocol C and the AI HUB address the mouse (01) on report F0.
    // A8A5:2255 is also the VGN N87's receiver; its report uses the keyboard target (02).
    public static bool TakesProtocolC(HidShape s) =>
        (s.Vendor is 0xA8A4 or 0xA8A5 && s.Product == 0x2255 ||
         s.Vendor is 0xA8A7 or 0xA8A9 && s.Product is 0x2213 or 0x2214 or 0x2218 or 0x2222 or 0x2224)
        && MouseShapes.Collection(s, 0xFF01, 0x10) && s.OutputLength >= 64 && s.InputLength >= 10 && s.OutputIds.Contains(0xF0);

    private static readonly BrandWay MouseWay = new("ajazz.mouse-c", WayTransport.Output,
        BrandFamilies.Frame(64, 0xF0, 0x30, 0x01), MouseBattery) { StripZero = true };

    public static readonly BrandWay N87Way = new("vgn.n87", WayTransport.Output, Dongles.N87Request(), Dongles.N87Battery) { Attempts = 1 };
    public static readonly BrandWay G7Way = new("mchose.gmouse", WayTransport.Output, Dongles.GmouseRequest(), Dongles.GmouseBattery)
        { StripZero = true, Attempts = 1, TimeoutMs = 800 };

    // The shared 2255 receiver also occurs with just report 0 (G7) or just F0 (N87 or AJAZZ).
    public static IEnumerable<BrandWay> GmouseWays(HidShape s)
    {
        if (Dongles.N87Ids.Contains((s.Vendor, s.Product)) && s.OutputLength >= 64 && s.Declares(N87Way)) yield return N87Way;
        if (TakesProtocolC(s)) yield return MouseWay;
        if ((s.Vendor, s.Product) != Dongles.N87Cable && s.OutputLength >= 65 && s.Declares(G7Way)) yield return G7Way;
    }

    private static BatteryRead? MouseBattery(byte[] r) =>
        r.Length >= 10 && r[0] == 0xF0 && r[1] == 0x30 && r[2] != 0x02 && r[8] is > 0 and <= 100 && r[9] <= 1
            ? new(r[8], r[9] == 1) : null;

    // AJ139 AI firmware can answer with an FA/D0 notification or require the older checksum.
    private static IReadOnlyList<BrandWay> MouseWays(HidShape s)
    {
        if (s.Product is not (0x2213 or 0x2214)) return [MouseWay];
        BatteryRead? Parse(byte[] r)
        {
            if (r.Length < 10 || r[0] != 0xF0 || r[1] != 0xFA) return MouseBattery(r);
            for (int i = 8; i < r.Length - 1; i++)
                if (r[i] == 0xD0 && r[i + 1] is > 0 and <= 100) return new(r[i + 1]);
            return null;
        }
        return [MouseWay with { Parse = Parse, Attempts = 1 }, MouseWay with
        {
            Name = "ajazz.mouse-c.legacy", Request = BrandFamilies.Frame(64, 0xF0, 0x30, 0x01, 0x31), Parse = Parse,
        }];
    }

    // ajazz.mkbms.cn takes the AF82's single output report on either configuration collection.
    // Its USB id can be shared; the info reply must also carry the AF82 driver number (0401).
    private static bool TakesAf82(HidShape s) =>
        (s.Name.Contains("AF82", StringComparison.OrdinalIgnoreCase) || (s.Vendor, s.Product) == (0x05AC, 0x024F))
        && (MouseShapes.Collection(s, 0x00C0, 1) || MouseShapes.Collection(s, 0xFF00, 0x0E))
        && s.OutputIds.Count == 1 && s.OutputLength is >= 4 and <= 65 && s.InputLength >= 41;

    private static bool Af82Info(byte[] r) => r.Length >= 41 && r[3] == 0x80 && r[4] == 0x20 && r[25] == 0x01 && r[26] == 0x04;

    private static BatteryRead? Af82Battery(byte[] r)
    {
        // Windows includes the input report id ahead of the driver's 40-byte minimum payload.
        if (!Af82Info(r)) return null;
        int flags = r[5];
        if ((flags & 0xC0) == 0xC0) return new(100);
        return r[6] <= 100 ? new(r[6], (flags & 0x80) != 0) : null;
    }

    private static BrandWay Af82Way(HidShape s)
    {
        byte id = s.OutputIds.Single();
        var request = BrandFamilies.Frame(s.OutputLength, id, 0x55, 0xAA, 0x80);
        return new("ajazz.af82", WayTransport.Converse, request, Af82Battery)
        {
            Converse = link =>
            {
                link.Write(request);
                if (WaitFor(link, Af82Info) is not { } info) return null;
                if (info[2] == 0xAA) return Af82Battery(info); // USB cable
                link.Write(BrandFamilies.Frame(s.OutputLength, id, 0x55, 0xBB, 0x00));
                if (WaitFor(link, r => r.Length >= 11 && r[2] == 0xBB && !(r[4] == 0x80 && r[5] == 0xFF && r[6] == 0xFF)) is not { } dongle) return null;
                return (dongle[5] & 0x80) == 0 ? new(null, Asleep: true) : Af82Battery(info);
            },
        };
    }

    private static byte[]? WaitFor(IHidExchange link, Func<byte[], bool> matches)
    {
        long until = Environment.TickCount64 + 600;
        for (long left = until - Environment.TickCount64; left > 0; left = until - Environment.TickCount64)
        {
            if (link.Read((int)left) is not { } reply) break;
            if (matches(reply)) return reply;
        }
        return null;
    }

    // AHM10 MAX Audio Center 1.0.29 selects the HID endpoint by input report 55.
    // Its audio INF also names the wired AHW10, so the audio VID/PID alone cannot select the headset.
    private static bool TakesAhm10(HidShape s) =>
        s.Name.Replace(" ", "").Contains("AHM10MAX", StringComparison.OrdinalIgnoreCase)
        && HeadsetPages.Vendor(s) && s.InputIds.Contains(0x55) && s.InputLength >= 4 && s.OutputLength >= 64;

    // AJAZZ's mice on the AHUB web driver (ajazz.x.isparkchip.com), vendor 0x363C, usage page 0xFFA0 usage 2, 64-byte reports
    // (#509). Output report 0B with command 13 (mouse info) is answered on input report 0A: 0A 13 <length> <result, 0 ok>, then
    // at 17 a charging flag (1 charging, on the cable and on the magnetic dock alike), at 18 the level and at 20 1 while the
    // receiver reaches the mouse. Command 14 (0B 14) answers 0A 14 <length> <result> <awake, 0 asleep>; a receiver is asked it
    // first, so a sleeping mouse is not asked for its info. Measured on the AJ200P NL AI MC's receiver 363C:ED00 by the issue's
    // reporter (72 %: 0A 13 37 00 00 FE F6 98 CD E3 85 2B 01 2B 01 02 01 00 48 00 01; on the dock 96 %: .. 01 60 00 01;
    // 0A 14 03 00 01 awake, 0A 14 03 00 00 asleep). The other models' ids come from the driver, and the same reading from
    // qu1ncky/BatteryTray's ajazz_ahub.rs (MIT); not measured. 0xED20 on the same vendor is the K203 keyboard, not read here.
    public const int AhubVendor = 0x363C;

    // Each model: its cable first, then its receivers.
    private static readonly (string Model, int[] Products)[] AhubModels =
    [
        ("AJAZZ T520", [0xED01, 0xED02]), ("AJAZZ T520", [0xED50, 0xED51]),
        ("AJAZZ AJ200 / AJ200P", [0xED03, 0xED05]), ("AJAZZ AJ200P NL AI MC", [0xED06, 0xED00]),
        ("AJAZZ AJ200 / AJ200P", [0xED07, 0xED08, 0xFC08]), ("AJAZZ AJ200 / AJ200P", [0xED09, 0xED0A, 0xFC0A]),
        ("AJAZZ AJ200 / AJ200P", [0xED0B, 0xED0C, 0xFC0C]), ("AJAZZ AJ200 / AJ200P", [0xED1B, 0xED1C, 0xFC1C]),
        ("AJAZZ AJ200 / AJ200P", [0xED1D, 0xED1E, 0xFC1E]), ("AJAZZ AJ200 / AJ200P", [0xED25, 0xED26, 0xFC26]),
        ("AJAZZ AJ139 V4", [0xED52, 0xED53]), ("AJAZZ AJ139 V4", [0xED54, 0xED55]), ("AJAZZ AJ139 V4", [0xED56, 0xED57]),
        ("AJAZZ AJ139 V4", [0xED58, 0xED59]), ("AJAZZ AJ139 V4", [0xED5A, 0xED5B]), ("AJAZZ AJ139 V4", [0xED5C, 0xED5D]),
        ("AJAZZ AJ139 V4", [0xED5E, 0xED5F]),
        ("AJAZZ AJ139P", [0xED0E, 0xED0F]), ("AJAZZ AJ139P", [0xED10, 0xED11]), ("AJAZZ AJ139P", [0xED27, 0xED28]),
        ("AJAZZ AJ139P", [0xED29, 0xED2A]),
        ("AJAZZ AJ159 V3", [0xED21, 0xED22]), ("AJAZZ AJ159 V3", [0xED12, 0xED13]), ("AJAZZ AJ159 V3", [0xED15, 0xED16]),
        ("AJAZZ AJ159 V3", [0xED17, 0xED18]),
        ("AJAZZ AJ135 V2 Ultra", [0xED2B, 0xED2C]), ("BOW MB163P", [0xEF01, 0xEF02]),
    ];

    public static string? AhubModel(int product) => AhubModels.FirstOrDefault(m => m.Products.Contains(product)).Model;
    public static bool IsAhubCable(int product) => AhubModels.Any(m => m.Products[0] == product);

    public static bool TakesAhub(HidShape s) => s.Vendor == AhubVendor && AhubModel(s.Product) is not null
        && MouseShapes.Collection(s, 0xFFA0, 0x02) && s.InputLength >= 21 && s.OutputLength >= 64;

    public static byte[] AhubRequest(byte command) => BrandFamilies.Frame(64, 0x0B, command);

    private static bool AhubAnswer(byte[] r, byte command, int length) =>
        r.Length >= length && r[0] == 0x0A && r[1] == command && r[2] != 0 && r[3] == 0x00;

    public static BatteryRead? AhubBattery(byte[] r, bool receiver)
    {
        if (!AhubAnswer(r, 0x13, 21)) return null;
        if (receiver && r[20] != 1) return new(null, Asleep: true);
        return r[18] is > 0 and <= 100 ? new(r[18], r[17] == 1) : null;
    }

    public static bool? AhubAwake(byte[] r) => AhubAnswer(r, 0x14, 5) ? r[4] != 0 : null;

    public static BrandWay AhubWay(HidShape s) => IsAhubCable(s.Product)
        ? new("ajazz.ahub", WayTransport.Output, AhubRequest(0x13), r => AhubBattery(r, receiver: false)) { TimeoutMs = 800 }
        : new("ajazz.ahub", WayTransport.Output, AhubRequest(0x13), r => AhubBattery(r, receiver: true))
            { TimeoutMs = 800, Gate = AhubRequest(0x14), Gated = AhubAwake };

    public static IEnumerable<BrandFamily> Families =>
    [
        new("AJAZZ AHUB mouse", TakesAhub, s => [AhubWay(s)])
        { Prefix = "ajazz", Kind = _ => DeviceKind.Mouse, DisplayName = s => AhubModel(s.Product) },
        new("AJAZZ protocol C mouse", TakesProtocolC, MouseWays)
        { Prefix = "ajazz", Kind = _ => DeviceKind.Mouse },
        new("AJAZZ AF82", TakesAf82, s => [Af82Way(s)])
        { Prefix = "ajazz", Kind = _ => DeviceKind.Keyboard, DisplayName = _ => "AJAZZ AF82" },
        new("AJAZZ AHM10 MAX", TakesAhm10, _ => [new BrandWay("ajazz.ahm10", WayTransport.Output,
            Zhuaudio.CmediaRequest(), r => Zhuaudio.CmediaBattery(r, allowZero: true)) { Undeclared = true }])
        { Prefix = "ajazz", Kind = _ => DeviceKind.Headphones, DisplayName = _ => "AJAZZ AHM10 MAX" },
    ];
}
