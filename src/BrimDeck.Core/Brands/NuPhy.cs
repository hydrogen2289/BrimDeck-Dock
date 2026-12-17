namespace BrimDeck.Core;

// NuPhy 2.4 GHz receivers and NuPhyIO wireless keyboards (VID 0x19F5, which GravaStar's G-COME devices share; from drive.nuphy.io and
// documented protocol facts): matches any 65-byte configuration collection on 0x0001:0x0000 with report id 0, excluding
// known wired-only keyboards and all bootloader/upgrader PIDs (0x07xx, 0x1020, 0x6Fxx, 0x8A04, 0xAF0F, 0xFE00, 0xFF02, 0xFF20, 0xFF5A) or names.
// G-COME wireless keyboards (WH80: 0x8F01 dongle, 0xA011 / 0x6139 cable) answer GetBase (55 04 00 10 10 00 00 00) with
// the active mode at byte 8 (0 Gaming -> 0x0020, 1 Windows -> 0x0060, 2 Mac -> 0x00A0), then GetFunc
// 55 05 00 <sum> 01 <off lo> <off hi> 00 reads 1 byte from the profile function table (sum = low byte of payload bytes 4..63);
// the keyboard answers AA 05 00 <sum> 01 <off lo> <off hi> 00 <value> (low 7 bits percent, bit 7 charging), or the dongle
// pushes FA FB 07 00 <status> <percent> (battery) or FA FB 06 00 (wireless disconnected / asleep).
[BrandFamilies]
public static class NuPhy
{
    public const int Vendor = 0x19F5, U1Dongle = 0x2620, StepTimeoutMs = 400;
    public const ushort Profile0BatteryOffset = 0x0020, Profile1BatteryOffset = 0x0060, Profile2BatteryOffset = 0x00A0;

    private static readonly HashSet<int> WiredOnly =
    [
        0x1021, 0x1022, 0x1023, 0x1024, 0x1025,
        0x103D, 0x103E, 0x1041, 0x1045,
        0x32F5,
        // Wired-only G-COME magnetic HE keyboards listed by drive.nuphy.io (including alternate product IDs).
        0x6100, 0x6112, 0x6113, 0x6120, 0x6130, 0x6131, 0x6132, 0x6135, 0x6136, 0x6138,
        0xFE70, 0xFE71, 0xFEE0,
    ];

    // Known 2.4 GHz receivers and wireless-capable keyboards; U1 (0x2620) and unlisted wireless IDs fall back to the USB name.
    public static readonly IReadOnlyDictionary<int, string> KnownNames = new Dictionary<int, string>
    {
        [0x8F01] = "NuPhy WH80",
        [0x1026] = "NuPhy Kick75",
        [0x1027] = "NuPhy Kick75",
        [0x1028] = "NuPhy Air75 V3",
        [0x1029] = "NuPhy Air75 V3",
        [0x102A] = "NuPhy Air75 V3",
        [0x102B] = "NuPhy Air65 V3",
        [0x102C] = "NuPhy Halo75 Lite",
        [0x102D] = "NuPhy Air100 V3",
        [0x102E] = "NuPhy Halo96 Lite",
        [0x102F] = "NuPhy Halo65 Lite",
        [0x1030] = "NuPhy Node75",
        [0x1031] = "NuPhy Node75",
        [0x1032] = "NuPhy Node75",
        [0x1033] = "NuPhy Node75",
        [0x1034] = "NuPhy Node75",
        [0x1035] = "NuPhy Node75",
        [0x1036] = "NuPhy Node100",
        [0x1037] = "NuPhy Node100",
        [0x1038] = "NuPhy Node100",
        [0x1039] = "NuPhy Air100 V3",
        [0x103A] = "NuPhy Node100",
        [0x103B] = "NuPhy Node100",
        [0x103C] = "NuPhy Node100",
        [0x103F] = "NuPhy Air100 V3",
        [0x1040] = "NuPhy Air65 V3",
        [0x1042] = "NuPhy Air65 V3",
        [0x1043] = "NuPhy Halo75 V2",
        [0x1044] = "NuPhy Halo96 V2",
        [0x6139] = "NuPhy WH80",
        [0xA011] = "NuPhy WH80",
    };

    public static bool IsWh80(int product) => product is 0x8F01 or 0xA011 or 0x6139;

    // 19F5 is not NuPhy's alone: GravaStar's G-COME devices are on it too (GravaStar.OnGcomeVendor), and are not read here.
    public static bool IsExcluded(int product, string? name = "") => WiredOnly.Contains(product) || GravaStar.OnGcomeVendor.Contains(product)
        || product is (>= 0x0700 and <= 0x07FF) or 0x1020 or (>= 0x6F00 and <= 0x6FFF) or 0x8A04 or 0xAF0F or 0xFE00 or 0xFF02 or 0xFF20 or 0xFF5A
        || (!string.IsNullOrEmpty(name) && (name.Contains("Upgrader", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Boot", StringComparison.OrdinalIgnoreCase)
            || name.Contains("DFU", StringComparison.OrdinalIgnoreCase)));

    public static ushort ModeOffset(int mode) => (ushort)(mode * 0x40 + 0x20);

    // GetBase (0x04, 16 bytes from offset 0): returns active mode index at byte 8 (0 Gaming, 1 Windows, 2 Mac).
    public static byte[] BaseRequest() => BrandFamilies.Frame(65, 0x00, 0x55, 0x04, 0x00, 0x10, 0x10, 0x00, 0x00, 0x00);

    public static int? BaseMode(byte[] r)
    {
        int o = r.Length > 9 && r[0] == 0x00 && r[1] == 0xAA ? 1 : 0;
        if (r.Length < o + 9 || r[o] != 0xAA || r[o + 1] != 0x04 || r[o + 2] != 0x00
            || r[o + 4] < 1 || r[o + 5] != 0x00 || r[o + 6] != 0x00 || r[o + 7] != 0x00) return null;
        if (r[o + 3] != Checksum(r, o)) return null;
        return r[o + 8] <= 7 ? r[o + 8] : null;
    }

    public static byte[] Request(ushort offset)
    {
        byte lo = (byte)offset, hi = (byte)(offset >> 8);
        return BrandFamilies.Frame(65, 0x00, 0x55, 0x05, 0x00, (byte)(0x01 + lo + hi), 0x01, lo, hi, 0x00);
    }

    // Checksum of a 64-byte payload starting at o: low byte of the sum of payload bytes 4..63 (drive.nuphy.io calculateChecksum).
    private static byte Checksum(byte[] r, int o)
    {
        int sum = 0, end = Math.Min(r.Length, o + 64);
        for (int i = o + 4; i < end; i++) sum += r[i];
        return (byte)sum;
    }

    // Unsolicited DongleConnectionReport push: FA FB 07 <rsv> <status> <percent> (battery) or FA FB 06 00 (wireless disconnected / asleep).
    public static BatteryRead? PushBattery(byte[] r)
    {
        int p = r.Length > 4 && r[0] == 0x00 && r[1] == 0xFA ? 1 : 0;
        if (r.Length >= p + 4 && r[p] == 0xFA && r[p + 1] == 0xFB)
        {
            if (r[p + 2] == 0x07 && r.Length >= p + 6 && r[p + 4] <= 4 && r[p + 5] is > 0 and <= 100)
                return new(r[p + 5], r[p + 4] is 1 or 2 or 3);
            if (r[p + 2] == 0x06 && r[p + 3] == 0x00)
                return new(null, Asleep: true);
        }
        return null;
    }

    public static BatteryRead? Battery(byte[] r, ushort offset)
    {
        int o = r.Length > 9 && r[0] == 0x00 && r[1] == 0xAA ? 1 : 0;
        if (r.Length >= o + 9 && r[o] == 0xAA && r[o + 1] == 0x05 && r[o + 2] == 0x00
            && r[o + 4] == 0x01 && r[o + 5] == (byte)offset && r[o + 6] == (byte)(offset >> 8) && r[o + 7] == 0x00)
        {
            if (r[o + 3] != Checksum(r, o)) return null;
            int level = r[o + 8] & 0x7F;
            return level is > 0 and <= 100 ? new(level, (r[o + 8] & 0x80) != 0) : null;
        }
        return PushBattery(r);
    }

    // Two-step G-COME read (drive.nuphy.io Pt): query GetBase (0x04) for the active mode, then GetFunc (0x05) at mode * 64 + 32.
    public static BatteryRead? ReadGcome(IHidExchange link) => ReadGcome(link, () => Environment.TickCount64);
    public static BatteryRead? ReadGcome(IHidExchange link, Func<long> clock)
    {
        link.Write(BaseRequest());
        int? mode = null;
        long baseBy = clock() + StepTimeoutMs;
        while (mode is null && clock() < baseBy)
        {
            if (link.Read((int)Math.Max(1, baseBy - clock())) is not { } report) break;
            if (PushBattery(report) is { } pushed) return pushed;
            mode = BaseMode(report);
        }
        if (mode is not { } active) return null;
        ushort offset = ModeOffset(active);
        link.Write(Request(offset));
        long funcBy = clock() + StepTimeoutMs;
        while (clock() < funcBy)
        {
            if (link.Read((int)Math.Max(1, funcBy - clock())) is not { } report) break;
            if (Battery(report, offset) is { } battery) return battery;
        }
        return null;
    }

    public static bool Takes(HidShape shape) => shape.Vendor == Vendor && !IsExcluded(shape.Product, shape.Name)
        && shape.UsagePage == 0x0001 && shape.Usage == 0x0000 && shape.InputLength == 65 && shape.OutputLength == 65;

    private static BrandWay FuncWay(string name, ushort offset) => new(name, WayTransport.Output, Request(offset), r => Battery(r, offset))
    {
        TimeoutMs = StepTimeoutMs, Attempts = 1, StripZero = true,
    };

    public static IEnumerable<BrandFamily> Families =>
    [
        new("NuPhy", Takes, shape => IsWh80(shape.Product)
            ? [
                new BrandWay("nuphy.base", WayTransport.Converse, [0x00], _ => null)
                {
                    TimeoutMs = StepTimeoutMs, StripZero = true, Converse = ReadGcome,
                },
                FuncWay("nuphy.func1", Profile1BatteryOffset),
                FuncWay("nuphy.func0", Profile0BatteryOffset),
                FuncWay("nuphy.func2", Profile2BatteryOffset),
            ]
            : [
                FuncWay("nuphy.func1", Profile1BatteryOffset),
                FuncWay("nuphy.func0", Profile0BatteryOffset),
            ])
        {
            Kind = _ => DeviceKind.Keyboard,
            Prefix = "nuphy",
            DisplayName = shape => KnownNames.GetValueOrDefault(shape.Product),
        },
    ];
}
