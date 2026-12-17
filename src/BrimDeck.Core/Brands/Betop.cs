namespace BrimDeck.Core;

// BETOP (北通) controllers on their 2.4 GHz receivers and cables. The Kunpeng receiver has four collections: 3 the vendor
// one, 2 the mouse, 6 the keyboard and 5 the gamepad the controller is to Windows. Only the vendor one is asked; its page is
// written 0xFF00 in the HID specification's order, but Windows reports it as 0x00FF (both sources measured that), so either
// is taken. It takes output report 0x02 with command 0x15, zeros after (the report's own length); the answer is input report
// 02 15 <percent> 00 <state>, the state 0x50 on battery and 0x51 charging (its low nibble set while charging). A state whose
// high nibble is not 5 is no answer (the request read back is 02 15 00 00 00), and neither is a level of 0 (vigil-watt's BETOP
// notes, MIT: the receiver's placeholder while not ready). From oitsukiii/betop-battery (MIT; Kunpeng 20, checked against
// BETOP's own client on Windows 11) and HaloBattery's beitong.py (MIT; KP40D, from a capture of the official client).
//
// Some models scramble every byte after the report id, both ways (BETOP's client 2.6.2, its model scripts calling
// SetHidWriteEnc 1, the table in its native JoypadConnHelper): a byte's high nibble goes through Nibbles and its low nibble is
// XORed with 8, so the status command 0x15 goes out as 0xAD and the answer comes back scrambled the same way. The zeros that pad
// the report are sent as they are, as the client's own writes do. The plain 02 15 reaches such a model as command 0x4D, which
// it never answers (#348, the Kunpeng 20 BTP-KP20A on 20BC:5128). The KP20's script reads its state unmasked and a public
// implementation takes 1 as charging, so a scrambled answer's state is only read for its low nibble; the read-back request
// unscrambles to 02 15 08 08 08, which the 00 at [3] turns away. vigil-watt's log of 20DD:5128 sending 02 CD 09 0A 08 by
// itself unscrambles with the same table to the firmware report 02 55 01 02 00.
//
// The models, from the client's scripts (cable / receiver): scrambled Kunpeng 20 5126/5128, Kunpeng 40 5125/5127, 5145/5146,
// 5154/5155, 515D/515E, 5169/516A; plain Kunpeng 20 5158/5159, 516F/5170, Kunpeng 40 515B/515C, 5163/5164, 5165/5166, Kunpeng
// 50 5133/5134, 5149/514A, 5150/5151, 5152/5153, Kunpeng 70 512F/5130, 515F/5160, 516D/516E. 5125/5127 also has an older script
// that does not scramble, so it is asked scrambled first and plain after. Only reads are sent: the client's other commands
// set modes and profiles (0x11, 0x31), write or save the configuration (0x22, 0x62, 0xA2, 0xE2, 0x13, 0x23), vibrate (0x16),
// reset (0x36), enter a test mode (0x17), pair (0x27, 0x37) or update the firmware, and none of them is ever sent.
//
// The Kunpeng 20 Elite's receiver (20BC:5191, "BTP-KP20EB XINPUT DONGLE") is not asked: its 0x00FF / 3 collection has no known
// battery report, command or layout (myfinder-device-battery's research/batch4-protocols.md, AGPL; facts only).
[BrandFamilies]
public static class Betop
{
    public const int Vendor = 0x20BC, SecondVendor = 0x20DD;

    private static readonly byte[] Nibbles = [0x0, 0xA, 0x6, 0xF, 0x1, 0xC, 0x2, 0x9, 0xE, 0x3, 0x7, 0xD, 0x4, 0xB, 0x5, 0x8];
    private static readonly byte[] Unscrambled = Inverse();

    private static readonly HashSet<int> ScrambledProducts = [0x5126, 0x5128, 0x5125, 0x5127, 0x5145, 0x5146, 0x5154, 0x5155, 0x515D, 0x515E, 0x5169, 0x516A];
    private static readonly HashSet<int> BothProducts = [0x5125, 0x5127];
    private static readonly HashSet<int> PlainProducts = [0x5158, 0x5159, 0x516F, 0x5170, 0x515B, 0x515C, 0x5163, 0x5164, 0x5165, 0x5166,
        0x5133, 0x5134, 0x5149, 0x514A, 0x5150, 0x5151, 0x5152, 0x5153, 0x512F, 0x5130, 0x515F, 0x5160, 0x516D, 0x516E];

    public static byte Scramble(byte value) => (byte)((Nibbles[value >> 4] << 4) | ((value & 0x0F) ^ 0x08));
    public static byte Unscramble(byte value) => Unscrambled[value];

    private static byte[] Inverse()
    {
        var inverse = new byte[256];
        for (int value = 0; value < 256; value++) inverse[Scramble((byte)value)] = (byte)value;
        return inverse;
    }

    public static bool Scrambles(int product) => ScrambledProducts.Contains(product);
    public const int Kunpeng20Elite = 0x5191;

    public static byte[] Request() => BrandFamilies.Frame(2, 0x02, 0x15);
    public static BatteryRead? Battery(byte[] r)
        => r.Length >= 5 && r[0] == 0x02 && r[1] == 0x15 && r[3] == 0x00 && (r[4] & 0xF0) == 0x50 && r[2] is > 0 and <= 100 ? new(r[2], (r[4] & 0x0F) != 0) : null;

    public static byte[] ScrambledRequest() => BrandFamilies.Frame(2, 0x02, Scramble(0x15));
    public static BatteryRead? ScrambledBattery(byte[] r)
    {
        if (r.Length < 5 || r[0] != 0x02 || Unscramble(r[1]) != 0x15 || Unscramble(r[3]) != 0x00) return null;
        int level = Unscramble(r[2]);
        return level is > 0 and <= 100 ? new(level, (Unscramble(r[4]) & 0x0F) != 0) : null;
    }

    private static readonly BrandWay Plain = new("betop.status", WayTransport.Output, Request(), Battery) { TimeoutMs = 800 };
    private static readonly BrandWay Scrambled = new("betop.status.scrambled", WayTransport.Output, ScrambledRequest(), ScrambledBattery) { TimeoutMs = 800 };

    // BETOP PC client 2.6.2, joyconn.js and the sbd2 / axl2 / a2s scripts. RegisterDev supplies
    // report ID 2. The payload is a little-endian request ID (zero for getBaseInfo) and command 10.
    // The two layouts reply to the same request. One has an extra firmware byte before the level.
    private static BrandWay BaseInfo(string layout, int levelIndex, bool receiver = false)
    {
        byte[] request = receiver ? [2, 0x90, 0, 0, 0x10] : [2, 0, 0, 0x10];
        return new("betop.base." + layout, WayTransport.Output, request, report =>
        {
            if (report.Length < 9 || !report.AsSpan().StartsWith(request)) return null;
            // On unlisted models a byte can be firmware in one layout and battery in the other.
            int level;
            if (levelIndex != 0) level = report[levelIndex];
            else if (report[6] == report[7] || report[7] > 100) level = report[6];
            else if (report[6] > 100) level = report[7];
            else return null;
            return level is > 0 and <= 100 ? new BatteryRead(level) : null;
        }) { TimeoutMs = 800 };
    }

    private static readonly BrandWay Sparta = BaseInfo("sparta", 7);
    private static readonly BrandWay AsuraNs = BaseInfo("asura-ns", 6);
    private static readonly BrandWay AsuraReceiver = BaseInfo("receiver", 7, receiver: true);
    private static readonly BrandWay UnknownBase = BaseInfo("common", 0);

    // pgv1 and hh30 use the same status command but different battery fields, on distinct usage pages.
    private static readonly BrandWay Pangu = new("betop.pangu", WayTransport.Output, Request(), r =>
        r.Length >= 5 && r[0] == 2 && r[1] == 0x15 && r[2] is > 0 and <= 100
            ? new BatteryRead(r[2], (r[4] & 15) != 0) : null);
    private static readonly BrandWay Honghu = new("betop.honghu", WayTransport.Output, Request(), r =>
        r.Length >= 6 && r[0] == 2 && r[1] == 0x15 && r[5] is > 0 and <= 100 ? new BatteryRead(r[5]) : null);

    // t6p2a, t9, t9v2 and t9_yjwj: the extended input report has 23 payload bytes.
    // On a receiver the client checks both link bits before treating the controller as connected.
    private static bool ZeusReceiver(int product) => product is 0x500B or 0x5073 or 0x5074 or 0x5085 or 0x5106 or 0x5107;
    private static bool ZeusProduct(int product) => ZeusReceiver(product) || product is 0x502F or 0x5076 or 0x5077 or 0x5084 or 0x5104 or 0x5105;
    private static BrandWay Zeus(int product) => new("betop.zeus.input", WayTransport.Listen, [], r =>
    {
        if (r.Length != 24 || r[0] != 4) return null;
        if (product is not (0x500B or 0x502F or 0x5084 or 0x5085) && (r[23] & 0x80) != 0) return null;
        if (ZeusReceiver(product) && (r[23] & 0x48) != 0x48) return null;
        int level = r[1] & 7;
        if (level > 4 || (level == 0 && r.AsSpan(1).IndexOfAnyExcept((byte)0) < 0)) return null;
        return new BatteryRead(level switch { 0 => 0, 1 => 50, 2 => 80, _ => 100 }, Accuracy: BatteryAccuracy.Steps);
    });

    private static bool Takes(HidShape shape)
    {
        bool primary = shape.Vendor == Vendor;
        if (!primary && shape.Vendor != SecondVendor) return false;
        if (UsagePages.Is(shape.UsagePage, 0xFF80) && shape.Usage == 1 && shape.InputLength >= 5)
            return primary || shape.Product == 0x5162;
        if (UsagePages.Is(shape.UsagePage, 0xFF7A) && shape.Usage == 1 && shape.InputLength >= 6) return primary;
        if (!UsagePages.Is(shape.UsagePage, 0xFF00)) return false;
        if (ZeusProduct(shape.Product) && primary)
            return shape.Usage == 2 && shape.InputLength == 24 && shape.InputIds.Contains(4);
        return shape.Usage == 3 && shape.InputLength >= 5 && shape.Product != Kunpeng20Elite
            && (primary || ScrambledProducts.Contains(shape.Product) || PlainProducts.Contains(shape.Product)
                || shape.Name.Contains("BETOP", StringComparison.OrdinalIgnoreCase)
                || shape.Name.Contains("BEITONG", StringComparison.OrdinalIgnoreCase) || shape.Name.Contains("北通"));
    }

    private static IReadOnlyList<BrandWay> Ways(HidShape shape)
    {
        if (UsagePages.Is(shape.UsagePage, 0xFF80)) return [Pangu];
        if (UsagePages.Is(shape.UsagePage, 0xFF7A)) return [Honghu];
        if (shape.Usage == 2) return [Zeus(shape.Product)];
        if (BothProducts.Contains(shape.Product)) return [Scrambled, Plain];
        if (Scrambles(shape.Product)) return [Scrambled];
        if (PlainProducts.Contains(shape.Product)) return [Plain];
        return shape.Product switch
        {
            0x501B or 0x503B or 0x504C or 0x505B or 0x5064 or 0x5066 or 0x506C => [Sparta, Plain, Scrambled],
            0x505C or 0x5063 or 0x507E or 0x511B or 0x511C or 0x0719 => [AsuraNs, Plain, Scrambled],
            0x507F => [AsuraReceiver],
            _ when shape.InputLength >= 9 && shape.OutputLength >= 4 => [Plain, Scrambled, UnknownBase],
            _ => [Plain, Scrambled]
        };
    }

    public static IEnumerable<BrandFamily> Families =>
    [
        new("BETOP", Takes, Ways)
        { Kind = _ => DeviceKind.Controller, Prefix = "betop" },
    ];
}
