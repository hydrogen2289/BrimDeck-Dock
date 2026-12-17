namespace BrimDeck.Core;

// Keyboards on Bytech's vendor id 0x372E with Bytech's keyboard library (AtkOfficial's Bytech read), by its collection rather
// than one product at a time: VIA's raw collection (usage page 0xFF60, usage 0x61) with 64-byte output reports and a nonzero
// output report id, the battery asked with 0x87 (getBatteryStatus). The brands' web drivers each list their own:
// - AULA's A HUB 3.0 (hub.aulacn.com): 372E:103E on its cable, shared by the HERO 68 HE, 68 MINI, 68 Air, 68 XS, 68 HE JIS,
//   68 MINI Air, 75 HE, 75 Air, 84 HE (and JIS), 87 HE, 99 HE, 108 HE and the WIN68HE Ultra, told apart by their product
//   string; their 8K receiver 372E:106C is GravaStar's (GravaStar8K). The driver sends the battery request on the cable as on
//   the receiver (it shows the level only for the receiver).
// - GravaStar's GS HUB: the Mercury K98 Pro on 10E5 and 10FE (read by GravaStar's own family, its name kept).
// Not EWEADN's beiyin ids (EweadnMice.BeiyinReceivers: another SDK on usage page 0xFF00), and a collection with report 0
// alone is not taken (the library refuses it; a plain VIA board). Not measured by us.
// The model behind the 8K receiver (GravaStar.ReceiverBattery) is its Bytech UUID, asked once with 0x82 0x01 (getUuid, its
// six bytes big-endian in the answer from 7, report id first): A HUB names five of AULA's, and lists 0x11000000000F among
// the boards it reads the battery of without a name; GS HUB's K98 Pro is 0x14000000000C or 0x150000000019, and its UK,
// Japanese and Korean editions 0x14000000000E, 0x14000000000F and 0x140000000012 (device-*.js). Any other is not named.
[BrandFamilies]
public static class Bytech372E
{
    public const int Vendor = 0x372E, AulaHeroCable = 0x103E;
    public const string ReceiverFallback = "8K Wireless Keyboard";

    public static readonly (ulong Uuid, string Name)[] Uuids =
    [
        (0x12000000000A, "AULA HERO 68 Air"), (0x120000000010, "AULA HERO 68 XS"), (0x120000000015, "AULA HERO 75 HE"),
        (0x120000000004, "AULA HERO 68 MINI Air"), (0x120000000040, "AULA HERO 75 Air"), (0x11000000000F, "AULA Keyboard"),
        (0x14000000000C, "GravaStar Mercury K98 Pro"), (0x150000000019, "GravaStar Mercury K98 Pro"), (0x14000000000E, "GravaStar Mercury K98 Pro"),
        (0x14000000000F, "GravaStar Mercury K98 Pro"), (0x140000000012, "GravaStar Mercury K98 Pro"),
    ];
    // A UUID's model; "" for one not listed.
    public static string ModelOf(ulong uuid) => Uuids.FirstOrDefault(u => u.Uuid == uuid).Name ?? "";

    // The library's 63-byte packet behind the report id: command, argument, 0, one packet, packet 0, the data's length, the
    // data; at 62 the check 0xFF less (the report id plus the sum of the packet) mod 256.
    public static byte[] Packet(byte reportId, byte command, byte argument, params byte[] data)
    {
        var frame = BrandFamilies.Frame(64, [reportId, command, argument, 0x00, 0x01, 0x00, (byte)data.Length, .. data]);
        int sum = reportId; for (int i = 1; i < 63; i++) sum += frame[i];
        frame[63] = (byte)(0xFF - sum % 256);
        return frame;
    }
    public static byte[] UuidRequest(byte reportId) => Packet(reportId, 0x82, 0x01, new byte[6]);
    // The UUID in its answer (report id first), or null for any other report.
    public static ulong? Uuid(byte[] r)
    {
        if (r.Length < 13 || r[1] != 0x82 || r[2] != 0x01 || r[6] != 6) return null;
        ulong uuid = 0;
        for (int i = 7; i < 13; i++) uuid = uuid << 8 | r[i];
        return uuid == 0 ? null : uuid;
    }

    public static bool Cable(HidShape s) => s.Vendor == Vendor && s.Product != GravaStar.K98ProReceiver && !GravaStar.K98ProCables.Contains(s.Product)
        && !EweadnMice.BeiyinReceivers.Contains(s.Product) && MouseShapes.Collection(s, 0xFF60, 0x61) && s.OutputLength >= 64 && s.InputLength >= 9
        // A plain VIA board (report 0 alone) is not this library's, and is not taken (it would be listed as one that reports no level).
        && s.OutputIds.Any(id => id != 0);

    // AULA's HERO boards name themselves without the brand ("HERO 68 XS"); any other product string stands as it is.
    private static string? NameOf(HidShape s)
    {
        string name = s.Name.Trim();
        return s.Product == AulaHeroCable && name.Length > 0 && !name.StartsWith("AULA", StringComparison.OrdinalIgnoreCase) ? "AULA " + name : null;
    }

    public static IEnumerable<BrandFamily> Families =>
    [
        new("Bytech keyboard (372E)", Cable, s => s.OutputIds.Where(id => id != 0).Order().Take(1)
            .Select(id => new BrandWay("bytech.battery", WayTransport.Output, AtkOfficial.BytechRequest(id, id), AtkOfficial.BytechBattery) { TimeoutMs = 600 })
            .ToList())
        { Kind = _ => DeviceKind.Keyboard, Prefix = "bytech372e", DisplayName = NameOf },
    ];
}
