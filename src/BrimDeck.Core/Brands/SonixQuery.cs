namespace BrimDeck.Core;

// Keyboards on Sonix-platform 2.4 GHz receivers that answer the battery query 20 01 on their raw HID collection (usage page
// 0xFF60, usage 0x61, 33-byte input and output reports with report id 0): [0, 0x20, 0x01, zeros, checksum], the checksum the
// low byte of the sum of the 32 bytes before it (0x21). The answer, after the zero report id: [0x20, 0x01, 0x00, percent,
// zeros, checksum], the checksum the low byte of the sum of the 31 bytes before it. No charging state is sent. Zero is the
// keyboard asleep (and the request read back), not a level.
//
// - AULA F108 Pro and GANSS GS3104T-Pro (and the AULA F75 Max on the same platform) on 05AC:024F: Apple's ids, borrowed by
//   the receiver, which Apple's own wired Aluminium Keyboard carries too (it has no 0xFF60 collection) and Lofree's Flow
//   Lite84 receiver as well. The battery is on interface 3 only (interfaces 0 and 4 give none), so the collection is taken on
//   interface 3, or where the product string names the keyboard ("F108Pro Dongle" measured; GANSS, GS3104) when the
//   interface number moved. vigil-watt (MIT; GANSS capture 97 %, F108 Pro checked on the keyboard), aula-keyboard-battery-tray
//   and Aula-F75-Max-Driver (MIT; the same query and answer for the F75 Max).
// - EWEADN X87 on 0C45:FEFE, Sonix's id: EWEADN's driver takes only interface 3 (its interface 4 is the same page with 65-byte
//   reports and must not be written). vigil-watt (MIT; from the driver, measured at 100 %). The AULA F87 Pro V2D's receiver
//   carries 0C45:FEFE as well (aula-keyboard-battery-tray, MIT), so the receiver's own product string names the keyboard,
//   not "EWEADN X87".
// - The Huafenda platform's device-info read, which AJAZZ's, EWEADN's, Epomaker's and AULA's web drivers all send (AJAZZ's
//   ajazz.driveall.cn and hub, Epomaker's hub.epomaker.com, EWEADN's huafenda SDK): AA 10 <length> <address, 2> 00 <last
//   packet> 00, report id 0 first, the info read in packets of the report's size less 8 (24 bytes on the 2.4 GHz receivers'
//   33-byte collection, 56 on a 65-byte one), each answered 55 10 <length> <address, 2> .. with its data from 8. The info's
//   byte 16 is the link (0 cable, 1 Bluetooth, 2 2.4 GHz), 17 the level and 18 the charge state (1 and 2 while on the cable),
//   so the first packet carries them: it alone is asked (as the drivers' first packet; a 65-byte collection's single packet is
//   their last). AJAZZ's driver sends it on the 2.4 GHz receiver's interface 3 (0C45:FEFE, the collection the 20 01 query is
//   asked on), so it is that collection's second read; the other receivers and keyboards of the drivers' tables take it on
//   their own raw collection (HuafendaProducts). A level of 0 is not ready yet (EWEADN's SDK asks again then): no reading.
//   Not measured by us.
[BrandFamilies]
public static class SonixQuery
{
    public const int AppleVendor = 0x05AC, BorrowedReceiver = 0x024F, SonixVendor = 0x0C45, EweadnReceiver = 0xFEFE;

    public static byte[] Request()
    {
        var frame = BrandFamilies.Frame(33, 0x00, 0x20, 0x01);
        int sum = 0; for (int i = 0; i < 32; i++) sum += frame[i];
        frame[32] = (byte)sum;
        return frame;
    }

    // The input report without its zero report id.
    public static BatteryRead? Battery(byte[] r)
    {
        if (r.Length < 32 || r[0] != 0x20 || r[1] != 0x01 || r[2] != 0x00 || r[3] is 0 or > 100) return null;
        int sum = 0; for (int i = 0; i < 31; i++) sum += r[i];
        return (byte)sum == r[31] ? new(r[3]) : null;
    }

    // The device-info read's first packet for a collection whose output report is this long (report id included).
    public static byte[] HuafendaRequest(int outputLength)
        => outputLength >= 65 ? BrandFamilies.Frame(65, 0x00, 0xAA, 0x10, 0x38, 0x00, 0x00, 0x00, 0x01, 0x00)
            : BrandFamilies.Frame(33, 0x00, 0xAA, 0x10, 0x18, 0x00, 0x00, 0x00, 0x00, 0x00);
    // The answer without its zero report id.
    public static BatteryRead? Huafenda(byte[] r)
    {
        if (r.Length < 27 || r[0] != 0x55 || r[1] != 0x10 || r[2] < 19 || r[3] != 0x00 || r[4] != 0x00) return null;
        return r[25] is > 0 and <= 100 ? new(r[25], r[26] is 1 or 2) : null;
    }

    // The drivers' other Huafenda receivers and keyboards (0C45 is Sonix's id and 05AC Apple's, both shared, so only these):
    // AJAZZ's and EWEADN's receivers FEF9, FEFA, FEFC and FEFD, Epomaker's TH and G84 Pro series on 8006 to 8100 and the TH65's
    // receiver 8012, and the TH87 DE's 05AC:0250. LANGTU's (狼途) web driver langtu.driveall.cn (the same device-info read) lists
    // its cables on 0C45 from 8008 to 880C (T87, MC68, BOOM68, LT104-D, LT75 LED, LT95V2, L16, L17, L21, T88, T99PRO, X102Air).
    // EPOMAKER HUB also lists the HE80 on 8092 and the TH108 JP on FEFE's keyboard page (0xFF68; FEFE's 0xFF60 is EWEADN's
    // receiver below), as myfinder-device-battery's docs/epomaker-hub-rongyuan.md gives them (AGPL; facts only; not
    // measured). Not 05AC:024F's 0xFF68: the INFI75 on its cable has the same id and page and takes screen data there.
    public static readonly (int Vendor, int Product)[] HuafendaProducts =
    [
        .. new[] { 0xFEF9, 0xFEFA, 0xFEFC, 0xFEFD, 0x8006, 0x800A, 0x8009, 0x8010, 0x8100, 0x8007, 0x800B, 0x8011, 0x8012, 0x8092, 0xFEFE }.Select(product => (SonixVendor, product)),
        .. new[] { 0x8008, 0x8076, 0x8077, 0x8078, 0x8079, 0x8080, 0x8081, 0x8083, 0x8088, 0x8089, 0x808A, 0x8094, 0x8095, 0x80A1, 0x80A7, 0x80A8,
            0x80AA, 0x80AB, 0x80B2, 0x80B5, 0x80B7, 0x80BB, 0x80D3, 0x80E1, 0x8501, 0x880C }.Select(product => (SonixVendor, product)),
        // AULA's A HUB 3.0: the MINI 60 HE on 8032 and the MINI 60 HE PRO on 80A2 (its hfd class, the same read).
        (SonixVendor, 0x8032), (SonixVendor, 0x80A2),
        // ajazz-hub.com's tri-mode AK980, MK87 and AK820 cable configurations (FF68:0061).
        .. new[] { 0x8039, 0x8047, 0x80C1, 0x8016, 0x8019 }.Select(product => (SonixVendor, product)),
        (AppleVendor, 0x0250),
    ];
    // Their device-info collection (the drivers' first function block): the 2.4 GHz receivers' usage 0x61 on page 0xFF60 on
    // interface 3 alone (their interface 4 on the same page and the cables' 0xFF67 are the animation channels, never written),
    // the keyboards' on page 0xFF68; 33 or 65 bytes.
    private static readonly HashSet<int> HuafendaReceivers = [0xFEF9, 0xFEFA, 0xFEFC, 0xFEFD, 0x8012];
    public static bool HuafendaCollection(HidShape shape)
        => shape.Usage == 0x0061 && shape.InputLength is 33 or 65 && shape.OutputLength is 33 or 65
            && (Nut75(shape) ? Page(shape.UsagePage, 0xFF60) && shape.InputLength == 65 && shape.OutputLength == 65 && shape.Interface != 4
                : shape.Vendor == SonixVendor && HuafendaReceivers.Contains(shape.Product)
                ? Page(shape.UsagePage, 0xFF60) && shape.Interface == 3 : Page(shape.UsagePage, 0xFF68));
    public static bool TakesHuafenda(HidShape shape) => HuafendaProducts.Contains((shape.Vendor, shape.Product)) && HuafendaCollection(shape)
        || AulaKeyboard(shape) || AulaDongle(shape);

    // AULA's own keyboards on its vendor id 0x38A6, any product: A HUB 3.0 (hub.aulacn.com) reads all of them with this read
    // through its hfd and hfdMechanical classes (the MINI 68 HE series, F75 HE, F87 Pro V2, F108 Pro V2, NOVA series, F75 V2,
    // F75 Master, F87S 8K; 27xx and 2908), each listed on the keyboards' page 0xFF68, usage 0x61. The driver sends it on the
    // cable as on a receiver (it uses the level only on a receiver, and takes a cable as charging). AULA's other 38A6 boards
    // (the AG60, AG63, AG75, BOX 63, WIN EVO and SE series, AULA60, AULA 66, GALAXY 600) are on other pages with SDKs that read
    // no battery, so the page decides.
    public static bool AulaKeyboard(HidShape shape) => shape.Vendor == AulaMice.Vendor && Page(shape.UsagePage, 0xFF68) && shape.Usage == 0x0061
        && shape.InputLength is 33 or 65 && shape.OutputLength is 33 or 65 && !shape.Name.Contains("boot", StringComparison.OrdinalIgnoreCase);
    // AULA's dongles on Sonix's FEFC, which A HUB lists on 0xFF68 / 0x61 (the MINI68HE MAX's on 0xFF80 / 1, the NOVA98's on
    // 0xFF80 / 0x71) rather than the 0xFF60 interface 3 other brands' FEFC receivers are read on: only where the product
    // string is one A HUB lists for FEFC (its device table, and "AULA F108ProV2 Dongle" from its SDK's list of FEFC devices).
    // Its FEFE dongles on 0xFF68 are read by HuafendaProducts above; those it lists on FEFE's and FEF9's 0xFF60 (the MINI 68
    // HE PRO, F75 HE, MINI 60 HE PRO, F87S 8K and F75 Master dongles) only where that collection is the one the other
    // brands' receivers are read on (interface 3, TakesEweadn and HuafendaReceivers): their interface is not known.
    public static readonly string[] AulaDongles =
        ["AULA F108ProV2C Dongle", "AULA F108ProV2 Dongle", "AULA F87ProV2C Dongle", "AULA NOVA75 Pro", "F75 V2 Dongle", "AULA F75 V2 Dongle",
         "AULA NOVA87 Dongle", "AULA NOVA98 Dongle", "MINI60HE MAX Dongle", "MINI68HE MAX Dongle"];
    public static bool AulaDongle(HidShape shape) => shape.Vendor == SonixVendor && shape.Product == 0xFEFC
        && AulaDongles.Contains(shape.Name.Trim(), StringComparer.OrdinalIgnoreCase)
        && (Page(shape.UsagePage, 0xFF68) && shape.Usage == 0x0061 || Page(shape.UsagePage, 0xFF80) && shape.Usage is 0x0001 or 0x0071)
        && shape.InputLength is 33 or 65 && shape.OutputLength is 33 or 65;
    // An AULA board's name (its own 38A6 ids, its FEFC dongles, the MINI 60 HE cables): its product string without " Dongle",
    // with the brand in front where the string does not name it ("Epomaker x Aula F75 V2" stays as it is).
    public static string? AulaName(HidShape shape)
    {
        if (!AulaKeyboard(shape) && !AulaDongle(shape) && !(shape.Vendor == SonixVendor && shape.Product is 0x8032 or 0x80A2)) return null;
        string name = shape.Name.Trim();
        if (name.EndsWith(" Dongle", StringComparison.OrdinalIgnoreCase)) name = name[..^" Dongle".Length].TrimEnd();
        if (name.Length == 0 || name.Equals("AULA", StringComparison.OrdinalIgnoreCase)) return "AULA Keyboard";
        return name.Contains("AULA", StringComparison.OrdinalIgnoreCase) ? name : "AULA " + name;
    }
    private static BrandWay HuafendaWay(HidShape shape)
        => new("huafenda.info", WayTransport.Output, Nut75(shape) ? Nut75Request() : HuafendaRequest(shape.OutputLength), Huafenda)
            { TimeoutMs = 600, StripZero = true, Attempts = Nut75(shape) ? 1 : 2 };
    // On the 0C45:FEFE receiver, the AULA F87 Pro V2D behind it kept byte 26 at 0 with the cable plugged and unplugged (eight
    // answers each, myfinder-device-battery's upstream-protocols.md, a contributor's capture; AGPL; facts only), so it shows no
    // charging there; byte 26 is still read as charging, as on the other receivers.

    // WEIKAV's NUT75 receiver (0C45:FEF9, product string exactly "NUT75 2.4G"): its device-info collection is FF60 / 0x61 with
    // 65-byte reports on whichever interface it sits, and the read's length byte is 0x30 (AA 10 30 00 00 00 01). The answer is
    // read as above. myfinder-device-battery's weikav_nut75.py and upstream-protocols.md (AGPL; facts only; from a public
    // Windows reader and a user's collection list; not measured).
    public const string Nut75Name = "NUT75 2.4G";
    public static bool Nut75(HidShape shape) => shape.Vendor == SonixVendor && shape.Product == 0xFEF9 && shape.Name == Nut75Name;
    public static byte[] Nut75Request() => BrandFamilies.Frame(65, 0x00, 0xAA, 0x10, 0x30, 0x00, 0x00, 0x00, 0x01, 0x00);

    private static bool Page(int actual, int page) => actual == page || actual == ((page & 0xFF) << 8 | page >> 8);
    public static bool Collection(HidShape shape) => Page(shape.UsagePage, 0xFF60) && shape.Usage == 0x0061 && shape.InputLength == 33 && shape.OutputLength == 33;

    // The model a 05AC:024F receiver names, if it names one.
    public static string? Named(string name)
        => name.Contains("F108", StringComparison.OrdinalIgnoreCase) ? "AULA F108 Pro"
            : name.Contains("GANSS", StringComparison.OrdinalIgnoreCase) || name.Contains("GS3104", StringComparison.OrdinalIgnoreCase) ? "GANSS GS3104T-Pro"
            : null;

    public static bool TakesBorrowed(HidShape shape) => shape.Vendor == AppleVendor && shape.Product == BorrowedReceiver && Collection(shape)
        && (shape.Interface == 3 || Named(shape.Name) is not null);
    public static bool TakesEweadn(HidShape shape) => shape.Vendor == SonixVendor && shape.Product == EweadnReceiver && Collection(shape) && shape.Interface == 3;

    private static IReadOnlyList<BrandWay> Ways(string prefix, HidShape shape) =>
        [new BrandWay(prefix + ".query", WayTransport.Output, Request(), Battery) { TimeoutMs = 800, StripZero = true }, HuafendaWay(shape)];

    public static IEnumerable<BrandFamily> Families =>
    [
        new("AULA / GANSS", TakesBorrowed, shape => Ways("sonix", shape))
        { Kind = _ => DeviceKind.Keyboard, Prefix = "sonix", DisplayName = shape => Named(shape.Name) },
        new("EWEADN", TakesEweadn, shape => Ways("eweadn", shape))
        { Kind = _ => DeviceKind.Keyboard, Prefix = "eweadn" },
        new("Huafenda keyboard", TakesHuafenda, shape => [HuafendaWay(shape)])
        { Kind = _ => DeviceKind.Keyboard, Prefix = "huafenda", DisplayName = AulaName },
    ];
}
