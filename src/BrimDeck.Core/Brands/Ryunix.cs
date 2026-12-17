namespace BrimDeck.Core;

// Ryunix Kyu Pro MX1, the Amkette XS series and the EWEADN X23 Pro, one OEM firmware on Elan's shared vendor id 0x04F3, so
// only its products: 026F the receiver, 026E the cable (026D is the XS's Bluetooth id, whose collections are not opened).
// Nothing is sent: the configuration collection (usage page 0x0A, usage 0xC7 on the MX1 and 0 on the XS and X23 Pro)
// carries input report 0x04 with the mouse's status, 04 <active 0/1> <stage> <polling code> <percent> <battery status> ...,
// the status 0 discharging, 1 charging, 2 full on the cable. Active 0 is the receiver reporting a mouse that is not
// connected (MouseDock reads it as offline): the mouse asleep or off, its level not a reading. A polling code outside the
// firmware's table, a status above 2 or a percent above 100 is another report. The report is heard only when the mouse
// sends it: the MX1's contributed reports and MouseDock's X23 Pro reader take it as sent unasked, while Amkette's
// configurator asks for it by reading feature report 0x05, which this read does not do (a pass that hears nothing has no
// reading). From OpenMouse's Ryunix and Amkette modules (AGPL; facts only: a capture on a wired XS Flow 2 Speed,
// 04 01 02 01 64 02 00 00 01 20, 100 % full, and the MX1's contributed reports) and MouseDock's X23 Pro reader (MIT).
// The EWEADN X23 Pro's receiver (026F, product string "X23 Pro Receiver") is listened to for 1200 ms, its report about every
// five seconds by itself (myfinder-device-battery's eweadn_x23.py, AGPL; facts only; not measured), the level at 4 and, as
// on the other receivers, 1 at 5 while charging.
[BrandFamilies]
public static class RyunixMice
{
    public const int Vendor = 0x04F3;
    public static readonly int[] Products = [0x026E, 0x026F];
    private static readonly int[] PollingCodes = [0x08, 0x04, 0x02, 0x01, 0x11, 0x12, 0x14];

    public static BatteryRead? Battery(byte[] r)
    {
        if (r.Length < 7 || r[0] != 0x04 || r[1] > 1 || !PollingCodes.Contains(r[3]) || r[5] > 2 || r[4] > 100) return null;
        if (r[1] == 0) return new(null, Asleep: true);
        return r[4] > 0 ? new(r[4], r[5] == 1) : null;
    }

    public const string X23Name = "X23 Pro Receiver";
    public const int X23ListenMs = 1200;
    public static bool X23(HidShape shape) => shape.Product == 0x026F && shape.Name == X23Name;
    private static bool X23Collection(HidShape shape) => shape.InputLength == 32 && shape.InputIds.Count == 1 && shape.Interface is 1 or -1;
    public static BatteryRead? X23Battery(byte[] r, byte id)
        => r.Length >= 6 && r[0] == id && r.AsSpan(1).ContainsAnyExcept((byte)0) && r[4] <= 100 ? new(r[4], r[5] == 1) : null;

    public static bool Takes(HidShape shape) => shape.Vendor == Vendor && Products.Contains(shape.Product)
        && (MouseShapes.Collection(shape, 0x000A, 0xC7) || MouseShapes.Collection(shape, 0x000A, 0x00)) && shape.InputLength >= 7;

    public static IEnumerable<BrandFamily> Families =>
    [
        new("Ryunix", Takes, shape => X23(shape) ? X23Collection(shape)
                ? [new BrandWay("ryunix.x23", WayTransport.Listen, [], r => X23Battery(r, shape.InputIds.First())) { TimeoutMs = X23ListenMs, Attempts = 1 }] : []
            : [new BrandWay("ryunix.listen", WayTransport.Listen, [], Battery) { TimeoutMs = 600, Attempts = 1 }])
        { Kind = _ => DeviceKind.Mouse, Prefix = "ryunix" },
    ];
}
