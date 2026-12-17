namespace BrimDeck.Core;

// XIBERIA (西伯利亚 / CROCIRIS) headsets and mice.
// - Headsets on their 2.4 GHz receivers, vendor 0x36F9 (the receivers' own id; XIBERIA HUB binds any receiver whose
//   descriptor declares reports 0x55 and 0x41, not a product list, so every 36F9 collection on usage page 0xFF90 or 0xFF82,
//   usage 1, that declares 0x55, the command report, is asked: the two collections the receivers list, as
//   myfinder-device-battery's families/builtin/xiberia.json gives them, AGPL; facts only). Output report 0x55, 64 bytes:
//   55 65 01 00 (0x65 the battery, 01 the device index: the headset); the answer 55 65 01 <percent>, no charging state. From
//   Voltide's XiberiaT7Provider.cs (MIT; from XIBERIA HUB's ActHID.dll, checked on a T7, 36F9:F008). Index 00 is the
//   receiver, which answers 100 while it is plugged in: Voltide's T7 answered 55 65 00 64 to it every time and 55 65 01 25,
//   later 55 65 01 2A, to index 01 (its v2.1.6). The receiver also pushes frames for other indexes, passed over here; the
//   query read back (55 65 01 00) is no reading. Nothing is asked while XIBERIA HUB runs (xiberia.json: its process,
//   "XIBERIA HUB.exe").
// - Mice on the ds-mouse-hid protocol (X7, X7 Pro Max, X7 Ultra Max, X7S Ultra Max, Z7 Pro Max, Z7 Ultra Max on 0x36F9,
//   plus M7 on Compx's shared 0x3554:1111/1112; from hub.crociris.com and hub.xiberia.net, and Voltide's X7MouseProvider.cs,
//   MIT, checked on a 36F9:AA20 receiver): usage page 0xFF0A usage 1, unnumbered 64-byte input and output reports (65 bytes
//   with report id 0). Request 00 AA 12 00 00 (DeviceStatus); answer 00 55 12 <len> <result> <charging> <percent> <full>
//   <mode|channel> <wirelessConnected>. Result byte is ignored on 0x12 (invalid on unsolicited pushes per hub.xiberia.net,
//   ignored by hub.crociris.com uE and Voltide); on a 2.4 GHz receiver (mode == 1) wirelessConnected == 0 is the mouse
//   asleep/disconnected. Sent via Converse (flush once, up to 5 attempts × 350 ms without flushing between attempts so late
//   2.4 GHz RF replies are caught, matching hub.xiberia.net and Voltide). Shared receivers (AA20 X7 Receiver 8K, AA22 DS
//   Receiver) also answer 00 AA 14 00 00 (DongleStatus) with 00 55 14 <len>=5 00 <status> <vid LE> <pid LE> to identify
//   the paired mouse model.
// - Mice on the iton-mouse-hid / legacy-ex02 protocol (EX02, EX02 PRO on 0x36F9; from hub.crociris.com and hub.xiberia.net,
//   not measured on hardware): usage page 0xFFA0 usage 2, reports 0xA0 out / 0xA1 in (>= 33 bytes). Output A0 02 25
//   (GetDeviceInfo battery) answered as flat A1 02 25 <percent> or length-prefixed TLV A1 02 FF [02 <tag> <len> <val>...]
//   with tag 0x25; fallback output A0 02 answered as length-prefixed TLV A1 02 [FF] [02 <tag> <len> <val>...].
[BrandFamilies]
public static class Xiberia
{
    public const int Vendor = 0x36F9, CompxVendor = 0x3554;
    public const int X7Receiver8K = 0xAA20, DsReceiver = 0xAA22, M7Cable = 0x1111, M7Receiver = 0x1112;

    public const byte HeadsetIndex = 0x01;
    public static byte[] Request() => BrandFamilies.Frame(4, 0x55, 0x65, HeadsetIndex, 0x00);
    public static BatteryRead? Battery(byte[] r) => r.Length >= 4 && r[0] == 0x55 && r[1] == 0x65 && r[2] == HeadsetIndex && r[3] is > 0 and <= 100 ? new(r[3]) : null;

    private static bool Takes(HidShape s) => s.Vendor == Vendor && s.UsagePage is 0xFF90 or 0xFF82 && s.Usage == 0x0001 && s.InputLength >= 64 && s.OutputLength >= 64;
    public const string Hub = "XIBERIA HUB.exe";

    // ----- ds-mouse-hid (X7 / X7 Pro Max / X7 Ultra Max / X7S / Z7 / M7) -----

    public static bool TakesDsMouse(HidShape s) => (s.Vendor == Vendor || s.Vendor == CompxVendor && s.Product is M7Cable or M7Receiver)
        && MouseShapes.Collection(s, 0xFF0A, 0x01) && s.InputLength >= 65 && s.OutputLength >= 65;

    public const int DsAttempts = 5, DsAttemptTimeoutMs = 350, DsIdentifyTimeoutMs = 350;

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string? Name, int Tries)> PairedModels =
        new(StringComparer.OrdinalIgnoreCase);

    public static byte[] DsRequest() => BrandFamilies.Frame(65, 0x00, 0xAA, 0x12, 0x00, 0x00);

    public static BatteryRead? DsBattery(byte[] r)
    {
        if (r.Length < 7 || r[0] != 0x00 || r[1] != 0x55 || r[2] != 0x12) return null;
        int len = r[3];
        if (len == 1) return null;
        if (len >= 5 && len <= r.Length - 5 && r.Length >= 10 && (r[8] & 0x0F) == 1 && r[9] == 0) return new(null, Asleep: true);
        bool charging = r[5] == 1;
        bool full = (len == 0 || len >= 3) && r.Length >= 8 && r[7] == 1;
        int level = r[6];
        if (level is > 0 and <= 100) return new(level, charging);
        return level == 0 && full ? new(100, charging) : null;
    }

    public static byte[] DsDongleStatusRequest() => BrandFamilies.Frame(65, 0x00, 0xAA, 0x14, 0x00, 0x00);

    public static string? DsPairedModel(byte[] r)
    {
        if (r.Length < 10 || r[0] != 0x00 || r[1] != 0x55 || r[2] != 0x14 || r[3] < 5 || r[3] > r.Length - 5 || r[4] != 0x00) return null;
        if (r[5] != 1) return "";
        int vendor = r[6] | (r[7] << 8), product = r[8] | (r[9] << 8);
        if (vendor is 0 or 0xFFFF || product is 0 or 0xFFFF) return "";
        return MouseModel(vendor, product) ?? "";
    }

    // Converse exchange for ds-mouse-hid: HidBatteries flushes once before entry; retries up to DsAttempts without flushing
    // between attempts so a late 2.4 GHz RF reply from an earlier send is still caught. On shared receivers, queries 0x14
    // DongleStatus once a live percentage arrives (cached per collection key, up to BrandWay.IdentifyTries).
    public static BatteryRead? ReadDsMouse(IHidExchange exchange, bool shared = false, Func<long>? clock = null)
    {
        clock ??= () => Environment.TickCount64;
        var request = DsRequest();
        BatteryRead? read = null;
        for (int attempt = 0; attempt < DsAttempts && read is null; attempt++)
        {
            exchange.Write(request);
            long deadline = clock() + DsAttemptTimeoutMs;
            while (read is null)
            {
                long left = deadline - clock();
                if (left <= 0) break;
                if (exchange.Read((int)left) is not { } reply) break;
                read = DsBattery(reply);
            }
        }
        if (read is not { } got || !shared || got.Percent is null) return read;
        var known = PairedModels.GetValueOrDefault(exchange.Key);
        if (known.Name is null && known.Tries < BrandWay.IdentifyTries)
        {
            string? name = null;
            try
            {
                exchange.Write(DsDongleStatusRequest());
                long deadline = clock() + DsIdentifyTimeoutMs;
                while (name is null)
                {
                    long left = deadline - clock();
                    if (left <= 0) break;
                    if (exchange.Read((int)left) is not { } reply) break;
                    name = DsPairedModel(reply);
                }
            }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception or TimeoutException or System.IO.IOException) { }
            known = (name, known.Tries + 1);
            PairedModels[exchange.Key] = known;
        }
        return known.Name is { Length: > 0 } model ? got with { Model = model } : got;
    }

    public static string? MouseModel(int vendor, int product) => (vendor, product) switch
    {
        (Vendor, 0xAA10) => "XIBERIA X7",
        (Vendor, 0xAA23) => "XIBERIA X7 Pro Max",
        (Vendor, 0xAA25) => "XIBERIA X7 Ultra Max",
        (Vendor, 0xAA21) => "XIBERIA X7S Ultra Max",
        (Vendor, 0xAA27) => "XIBERIA Z7 Pro Max",
        (Vendor, 0xAA28) => "XIBERIA Z7 Ultra Max",
        (CompxVendor, M7Cable or M7Receiver) => "XIBERIA M7",
        (Vendor, 0xAA02 or 0xAA03 or 0xAA04) => "XIBERIA EX02 PRO",
        (Vendor, 0xAA05) => "XIBERIA EX02",
        _ => null,
    };

    // ----- iton-mouse-hid / legacy-ex02 (EX02 / EX02 PRO) -----

    public static bool TakesItonMouse(HidShape s) => s.Vendor == Vendor
        && MouseShapes.Collection(s, 0xFFA0, 0x02) && s.InputLength >= 33 && s.OutputLength >= 33;

    public static byte[] ItonBatteryRequest() => BrandFamilies.Frame(33, 0xA0, 0x02, 0x25);
    public static byte[] Ex02InfoRequest() => BrandFamilies.Frame(33, 0xA0, 0x02);

    // Direct flat answer A1 02 25 <percent>, or strict length-prefixed TLV A1 02 FF [02 <tag> <len> <val>...].
    public static BatteryRead? ItonBattery(byte[] r)
    {
        if (r.Length < 4 || r[0] != 0xA1 || r[1] != 0x02) return null;
        if (r[2] == 0x25) return r[3] is > 0 and <= 100 ? new(r[3]) : null;
        return r[2] == 0xFF ? ParseItonTlv(r, 3) : null;
    }

    // legacy-ex02 GetDeviceInfo answer: strict length-prefixed TLV A1 02 [FF] [02 <tag> <len> <val>...].
    public static BatteryRead? Ex02InfoBattery(byte[] r)
    {
        if (r.Length < 6 || r[0] != 0xA1 || r[1] != 0x02) return null;
        int start = r[2] == 0xFF ? 3 : 2;
        return start < r.Length && r[start] == 0x02 ? ParseItonTlv(r, start) : null;
    }

    private static BatteryRead? ParseItonTlv(byte[] r, int at)
    {
        int? level = null;
        int items = 0;
        while (at < r.Length)
        {
            if (r[at] == 0x00)
            {
                for (int i = at; i < r.Length; i++) if (r[i] != 0x00) return null;
                break;
            }
            if (at + 3 > r.Length) return null;
            byte cmd = r[at], tag = r[at + 1], len = r[at + 2];
            if (cmd != 0x02 || len == 0 || at + 3 + len > r.Length) return null;
            items++;
            if (tag == 0x25)
            {
                if (level is not null) return null;
                level = r[at + 3];
            }
            at += 3 + len;
        }
        return items > 0 && level is > 0 and <= 100 ? new(level.Value) : null;
    }

    private static IReadOnlyList<BrandWay> MouseWays(HidShape s)
    {
        if (TakesDsMouse(s))
        {
            bool shared = s.Vendor == Vendor && s.Product is X7Receiver8K or DsReceiver;
            return
            [
                new BrandWay("xiberia.ds-mouse", WayTransport.Converse, DsRequest(), DsBattery)
                {
                    Attempts = 1,
                    Undeclared = true,
                    Converse = exchange => ReadDsMouse(exchange, shared),
                }
            ];
        }
        return
        [
            new BrandWay("xiberia.iton-battery", WayTransport.Output, ItonBatteryRequest(), ItonBattery) { TimeoutMs = 800, Undeclared = true },
            new BrandWay("xiberia.ex02-info", WayTransport.Output, Ex02InfoRequest(), Ex02InfoBattery) { TimeoutMs = 800, Undeclared = true },
        ];
    }

    public static IEnumerable<BrandFamily> Families =>
    [
        // Also where Windows lists report 0x55 as an input report alone, as on the MCHOSE V9 PRO's receiver, which carries the same
        // pair of reports 0x55 and 0x41 (BrandWay.Undeclared; not measured on XIBERIA's).
        new("XIBERIA", Takes, _ => [new BrandWay("xiberia.battery", WayTransport.Output, Request(), Battery) { TimeoutMs = 800, Undeclared = true }])
        { Kind = _ => DeviceKind.Headphones, Prefix = "xiberia", StandAsideFor = [Hub] },
        new("XIBERIA mouse", s => TakesDsMouse(s) || TakesItonMouse(s), MouseWays)
        { Kind = _ => DeviceKind.Mouse, Prefix = "xiberia", DisplayName = s => MouseModel(s.Vendor, s.Product) },
    ];
}
