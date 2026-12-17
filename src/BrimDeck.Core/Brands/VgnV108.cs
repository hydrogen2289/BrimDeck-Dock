namespace BrimDeck.Core;

// The VGN V108 keyboard's 2.4 GHz receiver (391D:2A02; 0x391D is shared with other makers' receivers, so only this pair). VGN
// HUB asks it on interface 1 with output report 0x13, command 0x4A: 13 4A 01, zeros, and the low byte of the sum of bytes 0 to
// 18 at 19 (0x5E), 20 bytes. The answer is 13 4A 01 00 <metadata> <percent> <state> … with the same sum at 19, as in the
// captured 100 % answer 13 4A 01 00 02 64 01 … C5 from pull request #278 (nekox41, measured on a V108 receiver). Only a
// collection of interface 1 that declares report 0x13 with 20-byte reports is asked, and never a standard one (a pointer,
// mouse, keyboard, gamepad or system control collection, or a consumer one): which page the report sits on was not reported.
// VGN HUB's table (hub.vgnlab.com) gives the same frame to its other 13-frame receivers, on usage page 0xFF02, usage 2: the
// V98pro V3's 258A:024F and 027F, the V87 V2's 258A:027B and the N75 V2's 391D:2A01 (and the V108's 2A02 the same page). 258A
// is Sinowealth's id, shared by many products, so only those pairs, only on that collection, and only where it declares
// report 0x13 with 20-byte reports.
// The answer is read as myfinder-device-battery's vgn_beiying.py and upstream-protocols.md read it (AGPL; facts only): bytes 0
// to 3 and the sum checked, byte 4 not (packet metadata), the level 0 to 100 at 5, and the request read back no reading.
// Charging on 258A:024F is bit 0x10 of byte 6, which followed the cable at the same 99 % there (a user's report, its issue
// #190). On the other receivers byte 6 is the state the 13-frame keyboards on 41E4:2001 and 3554:FA09 carry: its high nibble
// set while charging, 01 (its low nibble) full off the cable, as in the captured 100 % answer.
[BrandFamilies]
public static class VgnV108
{
    public const int Vendor = 0x391D, Receiver = 0x2A02;

    public static byte[] Request()
    {
        var frame = BrandFamilies.Frame(20, 0x13, 0x4A, 0x01);
        frame[19] = Sum(frame);
        return frame;
    }
    private static byte Sum(byte[] frame) { int sum = 0; for (int i = 0; i < 19; i++) sum += frame[i]; return (byte)sum; }

    public static BatteryRead? Battery(byte[] r)
        => r.Length >= 20 && r[0] == 0x13 && r[1] == 0x4A && r[2] == 0x01 && r[3] == 0x00 && r[5] <= 100 && r[19] == Sum(r) && !r.AsSpan(0, 20).SequenceEqual(Request())
            ? new(r[5], (r[6] & 0xF0) != 0) : null;
    public static BatteryRead? Bit10Battery(byte[] r) => Battery(r) is { } read ? read with { Charging = (r[6] & 0x10) != 0 } : null;
    public const int Bit10Vendor = 0x258A, Bit10Receiver = 0x024F;

    // A generic desktop collection with a usage (usage 0 is left: vendors put their own reports there), or a consumer one.
    private static bool Standard(HidShape shape) => shape.UsagePage == 0x0001 && shape.Usage != 0 || shape.UsagePage == 0x000C;

    public static readonly (int Vendor, int Product, string Name)[] Receivers =
        [(0x258A, 0x024F, "VGN V98pro V3"), (0x258A, 0x027F, "VGN V98pro V3"), (0x258A, 0x027B, "VGN V87 V2"), (0x391D, 0x2A01, "VGN N75 V2")];

    public static IEnumerable<BrandFamily> Families =>
    [
        new("VGN V108", shape => shape.Vendor == Vendor && shape.Product == Receiver && shape.Interface == 1 && !Standard(shape)
                && shape.InputLength >= 20 && shape.OutputLength >= 20 && shape.OutputIds.Contains(0x13),
            _ => [new BrandWay("vgn-v108.battery", WayTransport.Output, Request(), Battery) { TimeoutMs = 600 }])
        { Kind = _ => DeviceKind.Keyboard, Prefix = "vgn", DisplayName = _ => "VGN V108" },
        new("VGN 13 receiver", shape => Receivers.Any(r => r.Vendor == shape.Vendor && r.Product == shape.Product) && MouseShapes.Collection(shape, 0xFF02, 0x0002)
                && shape.InputLength >= 20 && shape.OutputLength >= 20 && shape.OutputIds.Contains(0x13),
            shape => [new BrandWay("vgn.13", WayTransport.Output, Request(), shape.Vendor == Bit10Vendor && shape.Product == Bit10Receiver ? Bit10Battery : Battery) { TimeoutMs = 1000, Attempts = 1 }])
        {
            Kind = _ => DeviceKind.Keyboard, Prefix = "vgn",
            DisplayName = shape => shape.Name.Length > 0 ? null : Receivers.First(r => r.Vendor == shape.Vendor && r.Product == shape.Product).Name,
        },
    ];
}
