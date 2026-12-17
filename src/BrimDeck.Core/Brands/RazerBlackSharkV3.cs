namespace BrimDeck.Core;

// The Razer BlackShark V3 family ("AudioValkyrie" in Synapse's device bundles), on its vendor collection: usage page 0xFF14
// usage 1, interface 5, 64-byte frames with report id 02. Each model has a 2.4 GHz dongle and a USB-C cable id:
// - BlackShark V3 (057A dongle, 0579 cable) and V3 Pro (0577, 0576): OpenRazer #2567/#2794/#2838 (facts only).
// - BlackShark V3 Pro for PlayStation (101B dongle, 101C cable), V3 Pro for Xbox (0A55, 0A4E), V3 for Xbox (0A58, 0A51) and
//   V3 for PlayStation (101E, 101F): OpenSynapse's table of Synapse's device bundles (AGPL; facts only), where each cable's
//   bundle names its dongle and all of them share the device type of 0579/057A. OpenSynapse read 94 % from a 101B dongle
//   with the dongle frame below (its issue #3); the 101B collection is 0xFF14 usage 1 on interface 5 (BrimDeck #475).
// It answers neither the PA frames of the 2023 BlackShark nor Razer's 90-byte feature reports. A frame: 02 at 0, the status
// at 1 (02 in a reply), transaction 0x60 at 2, 4 + the argument count at 6, the transport at 9 (0x80 a query a dongle
// forwards to the headset, 0x00 one a cable's headset answers itself), the class at 10 (0x21 the battery, 0x2A charging,
// 0x02 the device's information), 0x00 (a request), 0x01 (a reply) or 0x02 (a push) at 11, the argument count at 12, the
// value at 13, and the XOR of bytes 0 to 61 at 62 (a reply with the XOR of bytes 1 to 61 is taken too, as Razer's MediaTek
// headsets with the same layout send it: RazerHeadsets). A value of 0xFF is "not ready" (the link not up yet). On a dongle Synapse
// sends two frames with transport 00 (class 02, then 2A) and the charging query before the battery query, and so does this
// read; the answers come as input reports. The charging answer is not read (it comes before the battery query, and the
// battery's read starts with the input reports flushed), so the reading has no charging state. A link-up push (class 0x20)
// is no reading. From HaloBattery's blackshark_v3.py (MIT; after a Synapse capture of this dongle on Windows showing 97 %,
// so the page as is: 02 02 60 00 00 00 05 00 00 80 21 01 01 61 ... A5). A cable is asked with transport 00 first, as
// Synapse's wired profile sends it (OpenSynapse, and the same layout Razer's MediaTek headsets use: RazerHeadsets), then
// as a dongle. The dongle resets its radio link when asked often (OpenRazer's daemon, asking every 2 seconds, kept resetting
// it; the driver's author advises minutes between queries): each read at most once in five minutes, the last reading
// standing between, and a single try. A dongle has only the one read; a cable, until one of its two reads is kept, may be
// asked both ways in the same pass. A switched-off headset does not answer (Windows gives no other sign of it).
[BrandFamilies]
public static class RazerBlackSharkV3
{
    public const int Vendor = 0x1532;
    public const byte Battery = 0x21, Charging = 0x2A, Init = 0x02;
    private const byte Dongled = 0x80, Wired = 0x00;

    public sealed record Model(string Name, int Dongle, int Cable);
    public static readonly Model[] Models =
    [
        new("Razer BlackShark V3", 0x057A, 0x0579),
        new("Razer BlackShark V3 Pro", 0x0577, 0x0576),
        new("Razer BlackShark V3 Pro for PlayStation", 0x101B, 0x101C),
        new("Razer BlackShark V3 Pro for Xbox", 0x0A55, 0x0A4E),
        new("Razer BlackShark V3 for PlayStation", 0x101E, 0x101F),
        new("Razer BlackShark V3 for Xbox", 0x0A58, 0x0A51),
    ];
    public static IEnumerable<int> Products => Models.SelectMany(model => new[] { model.Dongle, model.Cable });
    private static Model? Find(int product) => Array.Find(Models, model => model.Dongle == product || model.Cable == product);
    private static bool IsCable(int product) => Models.Any(model => model.Cable == product);

    public static byte[] Frame(byte command, byte transport = Dongled)
    {
        var frame = BrandFamilies.Frame(64, 0x02, 0x00, 0x60, 0x00, 0x00, 0x00, 0x04, 0x00, 0x00, transport, command);
        byte xor = 0;
        for (int i = 0; i < 62; i++) xor ^= frame[i];
        frame[62] = xor;
        return frame;
    }

    public static BatteryRead? Level(byte[] r)
    {
        if (r.Length < 63 || r[0] != 0x02 || r[1] != 0x02 || r[2] != 0x60 || r[10] != Battery || r[11] is not (0x01 or 0x02) || r[12] < 1) return null;
        byte xor = 0;
        for (int i = 1; i < 62; i++) xor ^= r[i];
        return (xor == r[62] || (byte)(xor ^ r[0]) == r[62]) && r[13] is > 0 and <= 100 ? new(r[13]) : null;
    }

    private static bool Takes(HidShape s) => s.Vendor == Vendor && Find(s.Product) is not null && s.UsagePage == 0xFF14 && s.Usage == 0x0001
        && s.Interface is 5 or -1 && s.OutputLength >= 64 && s.InputLength >= 64;

    private static BrandWay DongleRead() => new("blackshark-v3.battery", WayTransport.Output, Frame(Battery), Level)
    {
        Before = [Frame(Init, Wired), Frame(Charging, Wired), Frame(Charging)], GapMs = 50, TimeoutMs = 1000, Attempts = 1, MinIntervalMs = 300_000
    };
    private static BrandWay CableRead() => new("blackshark-v3.cable", WayTransport.Output, Frame(Battery, Wired), Level)
    {
        GapMs = 50, TimeoutMs = 1000, Attempts = 1, MinIntervalMs = 300_000
    };

    public static IEnumerable<BrandFamily> Families =>
    [
        new("Razer BlackShark V3", Takes, s => IsCable(s.Product) ? [CableRead(), DongleRead()] : [DongleRead()])
        { Kind = _ => DeviceKind.Headphones, Prefix = "razer-headset", DisplayName = s => Find(s.Product)?.Name },
    ];
}
