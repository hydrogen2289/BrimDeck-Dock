namespace BrimDeck.Core;

// Ninjutso mice on the PixArt platform (VID 0x093A, shared with other brands, so only the product ids NinjaForce's own web
// driver at ninjaforce.co lists): Sora V3 (receiver EB02, cable E010), TEN / TEN AIR (receiver EB01, cables E020 and EA01)
// and the third PixArt pair in NinjaForce's store (receiver EB03, cable E021).
// Collection: usage page 0xFF01, usage 0x0001, feature report 0x06 (16 bytes; 0xFF00 is the secure/control collection and is
// never asked, and a second FF01:0001 collection on EB02 without feature report 0x06 is skipped by HidShape.Declares).
// Read-only queries, report id first: [0x06, command, 0x00, 0x00, 0x01, 0x00 × 11].
// - 0x13 online (wireless receivers only, as NinjaForce's connect flow checks): reply byte 8 is 1 online, 0 asleep/offline.
// - 0x12 battery level: reply byte 8 is 1 to 100 percent.
// - 0x11 charging state: reply byte 8 non-zero while charging.
// Sources: NinjaForce's web driver (ninjaforce.co, CaGpxWb-.js and C3Dp1aN3.js), HaloBattery's providers/ninjutso_sora_v3.py
// (MIT; verified on a Sora V3 on both receiver EB02 and cable E010 in #462 and #483), and Wireless-Device-Battery-Monitor-CN's
// ninjutso.cpp (verified on a Ten Air on EB01 and E020; facts only).
[BrandFamilies]
public static class NinjutsoMice
{
    public const int Vendor = 0x093A;
    public const int SoraV3Receiver = 0xEB02, SoraV3Cable = 0xE010;
    public const int TenReceiver = 0xEB01, TenCable = 0xE020, TenAltCable = 0xEA01;
    public const int Pixart3Receiver = 0xEB03, Pixart3Cable = 0xE021;

    public const byte Report = 0x06, ChargingCommand = 0x11, BatteryCommand = 0x12, OnlineCommand = 0x13;
    public const int Length = 16;

    public static readonly int[] Receivers = [SoraV3Receiver, TenReceiver, Pixart3Receiver];
    public static readonly int[] Products = [SoraV3Receiver, SoraV3Cable, TenReceiver, TenCable, TenAltCable, Pixart3Receiver, Pixart3Cable];
    public static readonly (int Receiver, int Cable)[] Pairs =
    [
        (SoraV3Receiver, SoraV3Cable),
        (TenReceiver, TenCable),
        (TenReceiver, TenAltCable),
        (Pixart3Receiver, Pixart3Cable),
    ];

    public static bool IsReceiver(int product) => Receivers.Contains(product);

    public static byte[] Request(byte command) => BrandFamilies.Frame(Length, Report, command, 0x00, 0x00, 0x01);

    private static byte? Value(byte[] r, byte command)
    {
        if (r.Length < Length || r[0] != Report || r[1] != command) return null;
        if (r.AsSpan(0, Length).SequenceEqual(Request(command))) return null;
        return r[8];
    }

    public static bool? Online(byte[] r) => Value(r, OnlineCommand) switch { 0 => false, 1 => true, _ => null };

    public static BatteryRead? Battery(byte[] r) => Value(r, BatteryCommand) is > 0 and <= 100 and var level ? new(level) : null;

    public static bool? Charging(byte[] r) => Value(r, ChargingCommand) is { } state ? state != 0 : null;

    public static bool Takes(HidShape shape) => shape.Vendor == Vendor && Products.Contains(shape.Product)
        && MouseShapes.Collection(shape, 0xFF01, 0x0001) && shape.FeatureLength >= Length;

    private static string? DisplayName(HidShape shape) => shape.Product switch
    {
        SoraV3Receiver or SoraV3Cable => "Ninjutso Sora V3",
        TenReceiver or TenCable or TenAltCable => shape.Name.Length > 0 ? null : "Ninjutso TEN / TEN AIR",
        _ => null,
    };

    public static IEnumerable<BrandFamily> Families =>
    [
        new("Ninjutso", Takes, shape =>
        {
            bool receiver = IsReceiver(shape.Product);
            return
            [
                new BrandWay("ninjutso.pixart", WayTransport.Feature, Request(BatteryCommand), Battery)
                {
                    GapMs = 60,
                    Attempts = 4,
                    Gate = receiver ? Request(OnlineCommand) : null,
                    Gated = receiver ? Online : null,
                    Then = Request(ChargingCommand),
                    Charging = Charging,
                },
            ];
        })
        {
            Kind = _ => DeviceKind.Mouse,
            Prefix = "ninjutso",
            DisplayName = DisplayName,
        },
    ];
}
