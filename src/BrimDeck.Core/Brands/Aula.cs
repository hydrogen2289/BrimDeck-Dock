namespace BrimDeck.Core;

// AULA (狼蛛) mice with a read of their own (the SC580 shares EWEADN's receiver and is read there, EweadnMice).
// - SC380 Pro on its 2.4 GHz receiver 258A:0138 (Sinowealth's shared vendor id: this product only), usage page 0xFF02
//   usage 2, feature report 9 (520 bytes): [9, checksum, command, argument, 1, 0, length low, length high, data...], the
//   checksum the sum of the bytes after it. Command 09 argument 01 length 1 reads the battery; the answer comes back on the
//   same report with the header (and its checksum) echoed and the percent at 8. The request read back carries 0 there.
//   AULA's utility reads the battery only after the link read (07 00, 1 while the mouse is linked); what the receiver
//   answers for a mouse that is off is not documented, and the link read is not sent (a feature read cannot be asked
//   first). From OpenMouse's AULA SC380 Pro module (AGPL; facts only, from AULA's utility, verified on a receiver on
//   Windows). Try the cable (258A:0136) when it declares the matching 520-byte feature report.
// - L9 Ultra on its receiver 38A6:28FD (not AULA G9's 38A6:0030, which Pushes listens to), its 0xFFA8 usage 2 collection:
//   output report 0x0B with the status command 0x81, answered on input report 0x0A: 0A 81 ..., 1 at 17 while charging, the
//   percent at 18. From vigil-watt's AulaL9Codec (MIT; reported by a contributor; only the 0xFFA8 collection answers) and,
//   for the usage, MouseDock's AULA FFA8 family (MIT). The SC800 Max on its receiver 38A6:28E9 takes the same read: AULA's
//   hub lists it on the same 0xFFA8 usage 2 collection with the same SDK's 0x81 command (myfinder-device-battery's
//   upstream-protocols.md, AGPL; facts only; not measured). Its boot id 28ED is never sent to.
// - Every other mouse on AULA's own vendor id 0x38A6 that has the same collection: AULA's web driver A HUB 3.0
//   (hub.aulacn.com) drives all its 38A6 mice with one SDK on usage page 0xFFA8, usage 2, and asks each, on its cable and on
//   its receiver alike, with the same device-info command 0x81 (DevGetInfo) when it opens it; its device table lists the
//   receivers 28F9 (the X5, X5 Ultra, X6, X7, X9 Ultra, V9 Ultra, SC880, SC900 V2 and others), 28FD, 28E9 and 2F1A, and its
//   SDK's model table adds 2EE4 (M9 Pro, GT310) and 2F04 (G508, G298), with a cable id for each model (Models). Not measured by us beyond the L9 Ultra.
//   Each model's update-mode id (the table's bootPid, BootIds) is never asked, nor a collection whose product names a boot
//   loader. A receiver is asked once which mouse is behind it, the way the driver names it (getMouseExtraInfo): output
//   report 0x0B with DevGetMouseConfigExt 0xA0, answered 0A A0 <..> 00 (the status at 3, 0 for success) with the mouse's
//   vendor id at 4 and its product id at 6, both little-endian; the product id is the mouse's cable id, named from Models
//   (the driver's own name list where its two tables disagree). Unanswered, or an id not listed, the receiver shows as an
//   AULA mouse. The driver first asks whether a mouse is linked (0xD0); here the question is asked only after the status
//   read gave a level, so a mouse is.
// - Two other makers' mice the same driver reads with the same SDK and command (its hx class, 0xFFA8 / 2): the V3 Ultra B on
//   384C:1258 (receiver) and 2262 (cable), and the "6011" on 1A86:00BB (receiver) and 00BA (cable). 1A86 is WCH's id, shared
//   by many makers, so those two only with the product string the driver lists ("6011 Receiver", "6011 Mouse"); 384C only
//   with "V3 Ultra B". Named by their product string; not asked which mouse.
// - The AULA Neos75 keyboard on its dongle 6D66:8572 ("AULA-Neos75 dongle") and its cable 1EA7:4884 ("AULA-Neos75"; 1EA7 is
//   shared, so only with that name), on VIA's raw collection (0xFF60 / 0x61, report 0, 32 bytes): A HUB's yb class asks
//   readKeyboardData 0x51 mode 0x16 (the battery): 51 16 00 00 00 00 <CRC low> <CRC high> and zeros, the CRC-16/CCITT-FALSE
//   (polynomial 0x1021, initial 0xFFFF, no final xor) of the 32 bytes with 6 and 7 at 0 (51 16 00 00 00 00 B5 38). The
//   answer echoes 51 16 with 0 at 2 (the status) and at 5 the data's length (0: no data, which the driver takes as no
//   reading), the level at 8 and at 9 1 or 2 while charging. The dongle only with a product string naming the Neos75. The driver reads it every
//   60 s on the dongle and not on the cable; it first reads VIA's protocol version, which is not sent here. Not measured.
[BrandFamilies]
public static class AulaMice
{
    public const int Sc380Vendor = 0x258A, Sc380Receiver = 0x0138, L9Vendor = 0x38A6, L9Receiver = 0x28FD, Sc800MaxReceiver = 0x28E9;
    public const int Vendor = 0x38A6;

    // AULA's 38A6 mice as A HUB 3.0 lists them: the model, its cable id and the receiver it ships with (-1 where the driver
    // gives none). Where the driver's two tables disagree on an id (2F0C, 2F10), its naming list (the one it shows a receiver's
    // mouse by) is taken.
    public static readonly (string Name, int Cable, int Receiver)[] Models =
    [
        ("AULA L9", 0x28F7, 0x28F9), ("AULA L9 Ultra", 0x28FB, 0x28FD), ("AULA L9 Ultra+", 0x2F1E, 0x28FD),
        ("AULA SC800 Max", 0x2EE0, 0x28E9), ("AULA SC880 Max", 0x28E7, 0x28F9), ("AULA SC880 Ultra", 0x28FF, 0x28F9),
        ("AULA X5", 0x2F20, 0x28F9), ("AULA X5 MAX", 0x28E8, 0x28F9), ("AULA X5 Ultra", 0x2F08, 0x28F9), ("AULA X5 mini", 0x2F10, -1),
        ("AULA L5 Ultra", 0x2F0C, 0x28F9), ("AULA X6 MAX", 0x2F0A, 0x28F9), ("AULA X7 MAX", 0x2F0E, 0x28F9), ("AULA X9 Ultra", 0x2F14, 0x28F9),
        ("AULA V3 MAX", 0x2F18, 0x28F9), ("AULA V5 Ultra", 0x2EF8, 0x28F9), ("AULA V5 MAX", 0x2EFA, 0x28F9),
        ("AULA V9 Ultra", 0x2EF2, 0x28F9), ("AULA V9 Ultra+", 0x2EEE, 0x28F9),
        ("AULA SC900 V2", 0x2EFC, 0x28F9), ("AULA SC900 V2 Pro", 0x2EFE, 0x28F9), ("AULA SC900 V2 Ultra", 0x2EF4, 0x28F9),
        ("AULA SC900 V2 Master", 0x2EF6, 0x28F9),
        ("AULA GT330B MAX", 0x2EEC, 0x28F9), ("AULA GT330B Ultra", 0x2F12, 0x28F9), ("AULA GT340B MAX", 0x2EF0, 0x28F9),
        ("AULA GT340B Ultra", 0x2F16, 0x28F9),
        ("AULA M9 Pro Ultra", 0x2EE2, 0x2EE4), ("AULA M9 Pro Max", 0x2EE6, 0x2EE4), ("AULA GT310 Ultra", 0x2EE8, 0x2EE4), ("AULA GT310 MAX", 0x2EEA, 0x2EE4),
        ("G508 Mouse", 0x2F00, 0x2F04), ("G298 Mouse", 0x2F02, 0x2F04),
        ("SI-A01 Mouse", 0x2F06, 0x28F9), ("SI-A05 Mouse", 0x28EA, 0x28F9), ("SI-A15", 0x2F1C, -1), ("SI-A15 Ultra", 0x2F22, -1),
    ];
    // The receivers the driver lists (wireless 1): each may have several models behind it, so it is asked which (Identify).
    public static readonly HashSet<int> Receivers = [0x28E9, 0x28F9, 0x28FD, 0x2EE4, 0x2F04, 0x2F1A];
    // Every model's and receiver's update-mode id in the driver's table (bootPid), and 2F1B, the id after the 2F1A receiver
    // the table gives none for (every other boot id is its device's id plus one or a near neighbour).
    public static readonly HashSet<int> BootIds =
    [
        0x28EB, 0x28EC, 0x28ED, 0x28EE, 0x28F8, 0x28FA, 0x28FC, 0x28FE, 0x2900, 0x2EE1, 0x2EE3, 0x2EE5, 0x2EE7, 0x2EE9, 0x2EEB, 0x2EED,
        0x2EEF, 0x2EF1, 0x2EF3, 0x2EF5, 0x2EF7, 0x2EF9, 0x2EFB, 0x2EFD, 0x2EFF, 0x2F01, 0x2F03, 0x2F05, 0x2F07, 0x2F09, 0x2F0B, 0x2F0D,
        0x2F0F, 0x2F11, 0x2F13, 0x2F15, 0x2F17, 0x2F19, 0x2F1B, 0x2F1D, 0x2F1F, 0x2F21, 0x2F23,
    ];
    public const string MouseFallback = "AULA Mouse";
    // The other makers' mice on the same SDK (vendor, product, product string).
    public static readonly (int Vendor, int Product, string Name)[] Kin =
        [(0x384C, 0x1258, "V3 Ultra B"), (0x384C, 0x2262, "V3 Ultra B"), (0x1A86, 0x00BB, "6011 Receiver"), (0x1A86, 0x00BA, "6011 Mouse")];
    private static bool IsKin(HidShape shape)
        => Kin.Any(k => k.Vendor == shape.Vendor && k.Product == shape.Product && k.Name.Equals(shape.Name.Trim(), StringComparison.OrdinalIgnoreCase));

    // ----- The Neos75 -----

    public const int Neos75DongleVendor = 0x6D66, Neos75Dongle = 0x8572, Neos75CableVendor = 0x1EA7, Neos75Cable = 0x4884;
    public static ushort Crc16(ReadOnlySpan<byte> data)
    {
        int crc = 0xFFFF;
        foreach (byte b in data)
        {
            crc ^= b << 8;
            for (int i = 0; i < 8; i++) crc = (crc & 0x8000) != 0 ? (crc << 1 ^ 0x1021) & 0xFFFF : crc << 1 & 0xFFFF;
        }
        return (ushort)crc;
    }
    // Report id 0 first, then the 32 bytes.
    public static byte[] Neos75Request()
    {
        var frame = BrandFamilies.Frame(33, 0x00, 0x51, 0x16);
        ushort crc = Crc16(frame.AsSpan(1, 32));
        frame[7] = (byte)crc; frame[8] = (byte)(crc >> 8);
        return frame;
    }
    // The answer without its zero report id.
    public static BatteryRead? Neos75(byte[] r)
        => r.Length >= 32 && r[0] == 0x51 && r[1] == 0x16 && r[2] == 0x00 && r[5] >= 1 && r[8] is > 0 and <= 100 && r[9] <= 2 ? new(r[8], r[9] is 1 or 2) : null;
    private static bool Neos75Collection(HidShape s)
        => MouseShapes.Collection(s, 0xFF60, 0x61) && s.OutputLength >= 33 && s.InputLength >= 33 && (s.OutputIds.Count == 0 || s.OutputIds.Contains(0x00))
            && (s.Vendor == Neos75DongleVendor && s.Product == Neos75Dongle && s.Name.Contains("Neos75", StringComparison.OrdinalIgnoreCase)
                || s.Vendor == Neos75CableVendor && s.Product == Neos75Cable && s.Name.Trim().Equals("AULA-Neos75", StringComparison.OrdinalIgnoreCase));

    public static byte[] IdentifyRequest() => BrandFamilies.Frame(3, 0x0B, 0xA0, 0x00);
    // The mouse behind a receiver (IdentifyRequest's answer), its name from Models; "" for an answer whose id is not listed
    // (asked no more), null for any other report.
    public static string? MouseModel(byte[] r)
    {
        if (r.Length < 8 || r[0] is not (0x0A or 0x0B) || r[1] != 0xA0 || r[3] != 0x00) return null;
        // AULA's vendor id and a product id: the request read back (zeros there) and an empty answer are none.
        int vendor = r[4] | r[5] << 8, product = r[6] | r[7] << 8;
        if (vendor != Vendor || product == 0) return null;
        return Models.FirstOrDefault(m => m.Cable == product).Name ?? "";
    }
    // A cable's model, or null (its product string then names it).
    public static string? CableName(int product) => Models.FirstOrDefault(m => m.Cable == product).Name;

    // A receiver and the mice it ships with on their cables: the receiver's entry is left out when the cable read it.
    public static IEnumerable<(int Receiver, int Cable)> Twins => Models.Where(m => m.Receiver >= 0).Select(m => (m.Receiver, m.Cable));

    public static byte[] Sc380Request()
    {
        var frame = BrandFamilies.Frame(8, 0x09, 0x00, 0x09, 0x01, 0x01, 0x00, 0x01, 0x00);
        int sum = 0;
        for (int i = 2; i < frame.Length; i++) sum += frame[i];
        frame[1] = (byte)sum;
        return frame;
    }
    public static BatteryRead? Sc380(byte[] r)
        => r.Length >= 9 && r[0] == 0x09 && r[2] == 0x09 && r[3] == 0x01 && r[4] == 0x01 && r[5] == 0x00 && r[6] == 0x01 && r[7] == 0x00
            && r[8] is > 0 and <= 100 ? new(r[8]) : null;

    public static BatteryRead? AulaA9(byte[] r)
    {
        if (r.Length < 4 || r[0] != 0x55 || r[1] != 0x65 || r[3] == 0x00) return null;
        if (r[3] == 0x1A) return new(null, Asleep: true);
        return r[2] is > 0 and <= 100 ? new(r[2], r[3] is 0x03 or 0x04) : null;
    }

    public static byte[] L9Request() => BrandFamilies.Frame(2, 0x0B, 0x81);
    public static BatteryRead? L9(byte[] r)
        => r.Length >= 19 && r[0] == 0x0A && r[1] == 0x81 && r[17] <= 1 && r[18] is > 0 and <= 100 ? new(r[18], r[17] == 1) : null;

    private static bool Sc380Collection(HidShape shape) => shape.Vendor == Sc380Vendor && (shape.Product == Sc380Receiver || shape.Product == 0x0136 && shape.FeatureLength == 520)
        && MouseShapes.Collection(shape, 0xFF02, 0x02) && shape.FeatureLength >= 9;
    private static bool L9Collection(HidShape shape) => (shape.Vendor == Vendor && !BootIds.Contains(shape.Product)
            && !shape.Name.Contains("boot", StringComparison.OrdinalIgnoreCase) || IsKin(shape))
        && MouseShapes.Collection(shape, 0xFFA8, 0x02) && shape.InputLength >= 19 && shape.OutputLength >= 3;
    // A receiver several models share, asked which mouse it has: the listed ones but the SC800 Max's (it has no other), and
    // an id the table does not give whose product says it is a receiver.
    private static bool SharedReceiver(HidShape shape) => shape.Vendor == Vendor && shape.Product != Sc800MaxReceiver
        && (Receivers.Contains(shape.Product) || CableName(shape.Product) is null
            && (shape.Name.Contains("Receiver", StringComparison.OrdinalIgnoreCase) || shape.Name.Contains("Dongle", StringComparison.OrdinalIgnoreCase)));
    private static string? MouseName(HidShape shape) => shape.Vendor != Vendor && shape.Vendor != Sc380Vendor ? null : shape.Product switch
    {
        Sc380Receiver or 0x0136 when shape.Vendor == Sc380Vendor => "AULA SC380 Pro",
        Sc800MaxReceiver => "AULA SC800 Max",
        L9Receiver => "AULA L9 Ultra",
        _ when SharedReceiver(shape) => MouseFallback,
        _ => CableName(shape.Product),
    };

    public static IEnumerable<BrandFamily> Families =>
    [
        new("AULA mouse", shape => Sc380Collection(shape) || L9Collection(shape), shape => Sc380Collection(shape)
            ? [new BrandWay("aula.sc380", WayTransport.Feature, Sc380Request(), Sc380)]
            : [new BrandWay("aula.l9", WayTransport.Output, L9Request(), L9)
                { TimeoutMs = 600, Identify = SharedReceiver(shape) ? IdentifyRequest() : null, Identity = SharedReceiver(shape) ? MouseModel : null }])
        {
            Kind = _ => DeviceKind.Mouse, Prefix = "aula-mouse", DisplayName = MouseName,
        },
        new("AULA Neos75", Neos75Collection, _ => [new BrandWay("aula.neos75", WayTransport.Output, Neos75Request(), Neos75) { TimeoutMs = 800, StripZero = true }])
        { Kind = _ => DeviceKind.Keyboard, Prefix = "aula-keyboard", DisplayName = _ => "AULA Neos75" },
        // The AULA A9 headset's base (38A6:001D, named "AULA-A9" or "AULA-A9 PC"): AULA's web driver asks it with output report
        // 0x55, 55 65 00 and zeros to 64 bytes, on usage page 0xFF90, usage 1, and reads 55 65 <percent> <state>, the state
        // 03 and 04 charging (the driver takes both so, the level as read), 1A the headset not linked: the frame ATK's N9 V2
        // answers, whose 04 means full there (AulaA9). Not measured by us. Also sent where Windows lists report 0x55 as an input
        // report alone, as on the MCHOSE V9 PRO's receiver (BrandWay.Undeclared).
        new("AULA headset", shape => shape.Vendor == L9Vendor && shape.Product == 0x001D && HeadsetPages.Is(shape, 0xFF90) && shape.Usage == 0x0001
                && shape.InputLength >= 4 && shape.OutputLength >= 64
                && shape.Name.Trim() is var name && (name.Equals("AULA-A9", StringComparison.OrdinalIgnoreCase) || name.Equals("AULA-A9 PC", StringComparison.OrdinalIgnoreCase)),
            _ => [new BrandWay("aula.a9", WayTransport.Output, BrandFamilies.Frame(64, 0x55, 0x65, 0x00), AulaA9) { TimeoutMs = 1000, Undeclared = true }])
        { Kind = _ => DeviceKind.Headphones, Prefix = "aula-headset", DisplayName = _ => "AULA A9" },
    ];
}
