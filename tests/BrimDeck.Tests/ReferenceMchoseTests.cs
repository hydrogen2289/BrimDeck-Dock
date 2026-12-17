using BrimDeck.Core;

// MCHOSE protocols & safety guards: 0x3837 RealTek allowlist & A5 V2 (100C), firmware-update PID exclusions, 0x4D (16B & V3 14B),
// Qhw sequence, 3033 Config (#291, K99 V3 included), BY flags & 41E4 (#387 G98 V2), Gmouse/G3 V2/G7 MAX,
// V9 PRO/G9 PRO/V9 Turbo+/X9 headsets, and report 0x55 input-only safety guards.
static class ReferenceMchoseTests
{
    private static byte[] Bytes(string hex) => Convert.FromHexString(hex.Replace(" ", ""));
    private static byte[] Padded(int length, string hex) { var f = new byte[length]; Bytes(hex).CopyTo(f, 0); return f; }
    private static byte[] Inverted(byte reportId, byte[] payload, int length = 21)
        => [reportId, 0xF9, .. Enumerable.Range(0, length - 2).Select(i => (byte)((i < payload.Length ? payload[i] : 0) ^ 0xFF))];
    private static byte[] Summed(params byte[] head) { var frame = new byte[20]; head.CopyTo(frame, 0); frame[19] = (byte)frame.Take(19).Sum(b => b); return frame; }
    private static byte[] Frame4D(byte length, byte vendorLow, byte vendorHigh, byte link, byte charge, byte level)
    {
        var frame = new byte[64];
        frame[0] = 0x4D; frame[1] = 0x01; frame[2] = 0x01; frame[3] = length; frame[5] = 0x09;
        frame[8] = vendorLow; frame[9] = vendorHigh; frame[8 + 10] = link; frame[8 + 11] = charge; frame[8 + 12] = level;
        byte check = 0; for (int i = 2; i < 8 + length; i++) check ^= frame[i];
        frame[8 + length] = check;
        return frame;
    }

    public static void Run(Action<string, bool> check)
    {
        RealtekAndA5V2(check);
        Frame4DAndQhw(check);
        KeyboardsAndBy(check);
        GmouseAndBeiyin(check);
        HeadsetsAndInput55Safety(check);
    }

    private static void RealtekAndA5V2(Action<string, bool> check)
    {
        // Safety guard: RealTek exchange on 0x3837 only for listed PIDs; firmware-update PIDs & MagDock excluded everywhere.
        // 1001: the K7 Ultra's receiver, read on a user's mouse since 1.3.1 (#250); the rest from the reference project.
        int[] listed = [0x1001, 0x100A, 0x100B, 0x1020, 0x4015, 0x4018, 0x4019, 0x4021, 0x4022, 0x4023];
        int[] updatePids = [0x1017, 0x2024, 0x2026, 0x2010, 0x200F, 0x303D];
        check("MCHOSE RealTek allowlist & firmware-update exclusion: only listed 0x3837 PIDs get RealTek; update PIDs and MagDock get nothing",
            Dongles.MchoseRealtekProducts.SetEquals(listed)
            && listed.All(p => Dongles.MchoseReads(p, "", 0xFF01, 1, 65, 65).Contains(Dongles.MchoseRead.Realtek))
            && Dongles.MchoseReads(0x1001, "MCHOSE K7 Ultra", 0xFF01, 1, 65, 65) is [Dongles.MchoseRead.Realtek, ..]
            && !Dongles.MchoseReads(0x1018, "", 0xFF01, 1, 65, 65).Contains(Dongles.MchoseRead.Realtek)
            && !Dongles.MchoseReads(0x1014, "MCHOSE A7 V3 Ultra+", 0xFF01, 1, 65, 65).Contains(Dongles.MchoseRead.Realtek)
            && !Dongles.MchoseReads(0x5011, "迈从无线鼠标", 0xFF01, 1, 65, 64).Contains(Dongles.MchoseRead.Realtek)
            && Dongles.MchoseReads(0x1012, "MCHOSE MagDock Mouse", 0xFF01, 1, 65, 65).Count == 0
            && updatePids.All(p => Dongles.MchoseReads(p, "", 0xFF00, 1, 65, 65, new HashSet<byte> { 0x55, 0x4D, 0x00 }, new HashSet<byte> { 0x11 }).Count == 0
                && Dongles.MchoseReads(p, "", 0xFF01, 1, 65, 65, new HashSet<byte> { 0x55, 0x4D, 0x00 }, new HashSet<byte> { 0x11 }).Count == 0)
            && Dongles.Find(0x5253, 0x1021, 0xFF01, "", 65) == Dongles.Protocol.MchoseRealtek
            && Dongles.Find(0x5253, 0x1021, 0xFF02, "", 65) is null
            && Dongles.Find(0x41E4, 0x1101, 0xFF01, "", 21) == Dongles.Protocol.MchoseRealtek
            && Dongles.Find(0x41E4, 0x1102, 0xFF01, "", 21) == Dongles.Protocol.MchoseRealtek
            && Dongles.Find(0x41E4, 0x1102, 0xFF0B, "", 21) is null);

        byte[] Status(byte charge, byte vl = 0x53, byte vh = 0x52) => Inverted(0x11, [vl, vh, 0x31, 0x00, 5, 2, 7, 0, 0x09, 80, charge]);
        var a7Sample = Bytes("11 F9 AC AD 8F FF F9 FA FC FD F6 9E FF 62 FF");
        check("MCHOSE RealTek protocol: inverted request/reply, asleep 0, charging (0x5253/0x3837 !=0 vs 0x41E4 ==1), and model lookup",
            Dongles.MchoseRealtekRequest(false) is { Length: 21 } r21 && r21[..4].SequenceEqual(new byte[] { 0x11, 0xF9, 0xFF, 0xFF })
            && Dongles.MchoseRealtekRequest(true) is { Length: 65 } r65 && r65[0] == 0x12
            && Dongles.MchoseRealtekBattery(a7Sample, 0x5253) == (new BatteryRead(97), 0x0070)
            && Dongles.MchoseRealtekModel(0x0070) == "MCHOSE A7" && Dongles.MchoseRealtekModel(0x1234) is null
            && Dongles.MchoseRealtekBattery(Status(2), 0x5253) == (new BatteryRead(80, true), 0x0031)
            && Dongles.MchoseRealtekBattery(Status(2, 0x37, 0x38), 0x3837) == (new BatteryRead(80, true), 0x0031)
            && Dongles.MchoseRealtekBattery(Status(1, 0xE4, 0x41), 0x41E4) == (new BatteryRead(80, true), 0x0031)
            && Dongles.MchoseRealtekBattery(Status(2, 0xE4, 0x41), 0x41E4) == (new BatteryRead(80), 0x0031)
            && Dongles.MchoseRealtekBattery(Inverted(0x11, [0x53, 0x52, 0x31, 0x00, 5, 2, 7, 0, 0x09, 0, 0]), 0x5253) == (new BatteryRead(null, Asleep: true), 0x0031)
            && Dongles.MchoseRealtekBattery(Inverted(0x11, []), 0x5253) is null
            && Dongles.MchoseRealtekBattery(Inverted(0x11, [0x53, 0x52, 0x31, 0x00, 5, 2, 7, 0, 0x09, 101, 0]), 0x5253) is null);

        var shortReq = Dongles.MchoseA5V2Request(21)!;
        var longReq = Dongles.MchoseA5V2Request(65)!;
        byte[] fields = [0x37, 0x38, 0x21, 0x40, 1, 0, 0, 0, 0x09, 41, 0];
        var payload = Dongles.MchoseA5V2Payload(Inverted(0x11, fields));
        // The mouse behind a 100C answers with its own id 41E4:1101 (WanCixiong/MCHOSE-Tray-Indicator's test sample).
        var a5Mouse = Dongles.MchoseA5V2Payload(Inverted(0x11, [0xE4, 0x41, 0x01, 0x11, 0x06, 0x02, 0x06, 0x00, 0x09, 81, 0]));
        check("MCHOSE A5 V2 (3837:100C): 21/65B request, 0xFF01/1 report 0x11 alone, vendor 3837/41E4 check and 0% kept",
            shortReq.Length == 21 && longReq.Length == 65 && longReq[..21].SequenceEqual(shortReq) && Dongles.MchoseA5V2Request(64) is null
            && Dongles.MchoseReads(0x100C, "MCHOSE A5 V2 Ultra", 0xFF01, 1, 21, 64).SequenceEqual([Dongles.MchoseRead.Realtek])
            && Dongles.MchoseReads(0x100C, "MCHOSE A5 V2 Ultra", 0xFF01, 1, 64, 64).Count == 0
            && Dongles.MchoseReads(0x100C, "MCHOSE A5 V2 Ultra", 0xFF01, 1, 65, 64, new HashSet<byte>(), new HashSet<byte> { 0x12 }).Count == 0
            && payload is not null && Dongles.MchoseA5V2Battery(payload) == (new BatteryRead(41), 0x4021)
            && a5Mouse is not null && Dongles.MchoseA5V2Battery(a5Mouse) == (new BatteryRead(81), 0x1101)
            && Dongles.MchoseA5V2Battery(Dongles.MchoseA5V2Payload(Inverted(0x11, [0x37, 0x38, 0x21, 0x40, 1, 0, 0, 0, 0x09, 41, 2]))!) == (new BatteryRead(41, true), 0x4021)
            && Dongles.MchoseA5V2Battery(Dongles.MchoseA5V2Payload(Inverted(0x11, [0x37, 0x38, 0x21, 0x40, 1, 0, 0, 0, 0x09, 0, 0]))!) == (new BatteryRead(0), 0x4021)
            && Dongles.MchoseA5V2Payload(Inverted(0x11, [0x53, 0x52, 0x21, 0x40, 1, 0, 0, 0, 0x09, 41, 0])) is null
            && Dongles.MchoseA5V2Payload(Inverted(0x12, fields)) is null && Dongles.MchoseA5V2Payload(shortReq) is null);
    }

    private static void Frame4DAndQhw(Action<string, bool> check)
    {
        var badSum = Frame4D(16, 0x37, 0x38, 2, 0, 83); badSum[24] ^= 1;
        var unsummed = Frame4D(16, 0x37, 0x38, 2, 0, 83); unsummed[2] = 0; unsummed[24] = 0;
        check("MCHOSE 0x4D: K7 V2 Ultra+ 16B & V3 14B replies, charge 1 vs 2 (cable), FE error, XOR/unsummed, and mouse-only routing",
            Dongles.MchoseRequest()[..9].SequenceEqual(new byte[] { 0x4D, 0x01, 0x01, 0x00, 0x00, 0x09, 0x00, 0x00, 0x08 })
            && Dongles.MchoseBattery(Bytes("4d 01 01 10 00 09 00 00 37 38 26 40 04 00 00 00 00 10 02 00 53 00 08 e4 d8")) == new BatteryRead(83)
            && Dongles.MchoseBattery(Frame4D(14, 0x37, 0x38, 2, 1, 70)) == new BatteryRead(70, true)
            && Dongles.MchoseBattery(Frame4D(14, 0x37, 0x38, 1, 2, 70)) == new BatteryRead(70)
            && Dongles.MchoseBattery(Frame4D(14, 0x37, 0x38, 0, 0, 70)) is null && Dongles.MchoseBattery(Frame4D(13, 0x37, 0x38, 2, 0, 70)) is null
            && Dongles.MchoseBattery(Frame4D(14, 0x53, 0x52, 2, 0, 70)) is null && Dongles.MchoseBattery(Bytes("4d 01 01 01 00 09 00 00 fe f7")) is null
            && Dongles.MchoseBattery(badSum) is null && Dongles.MchoseBattery(Dongles.MchoseRequest()) is null && Dongles.MchoseBattery(unsummed) == new BatteryRead(83)
            && Dongles.MchoseReads(0x5011, "迈从无线鼠标", 0xFF0B, 1, 0, 64).Contains(Dongles.MchoseRead.Frame4D)
            && !Dongles.MchoseReads(0x6045, "X9", 0xFF01, 1, 0, 64).Contains(Dongles.MchoseRead.Frame4D)
            && !Dongles.MchoseReads(0x4001, "MCHOSE K99 Keyboard", 0xFF01, 1, 0, 64).Contains(Dongles.MchoseRead.Frame4D));

        static byte[] Qhw(byte seq, byte status, byte level, byte length = 2)
        {
            byte[] body = [0x01, 0x03, length, 0x04, 0x09, 0x00, seq, status, level];
            byte xor = 0; foreach (var b in body[1..]) xor ^= b;
            return [0x4D, .. body, xor];
        }
        var none = new HashSet<byte>();
        check("MCHOSE Qhw (G98 V3 / K87 V3): sequence XOR, 0..100 & status 0/1/2, 0xFF80 report 0x4D alone, and CH585 update-mode exclusion",
            Dongles.MchoseQhwRequest(0).SequenceEqual(Bytes("4D 01 03 00 04 09 00 00 0E"))
            && Dongles.MchoseQhwRequest(5).SequenceEqual(Bytes("4D 01 03 00 04 09 00 05 0B"))
            && Dongles.MchoseQhw(Qhw(5, 1, 55), 5) == new BatteryRead(55, true) && Dongles.MchoseQhw(Qhw(5, 0, 0), 5) == new BatteryRead(0)
            && Dongles.MchoseQhw(Qhw(5, 2, 100), 5) == new BatteryRead(100) && Dongles.MchoseQhw(Qhw(4, 0, 55), 5) is null
            && Dongles.MchoseQhw(Qhw(5, 0, 55, length: 3), 5) is null && Dongles.MchoseQhw(Qhw(5, 0, 101), 5) is null
            && Dongles.MchoseQhw(Dongles.MchoseQhwRequest(5), 5) is null
            && Dongles.MchoseReads(0x1015, "MCHOSE G98 V3 2.4G", 0xFF80, 1, 0, 32, new HashSet<byte> { 0x4D }, none).SequenceEqual([Dongles.MchoseRead.Qhw])
            && Dongles.MchoseReads(0x2023, "MCHOSE K87 V3", 0xFF80, 1, 0, 32, new HashSet<byte> { 0x4D }, none).SequenceEqual([Dongles.MchoseRead.Qhw])
            && Dongles.MchoseReads(0x1015, "CH585", 0xFF80, 1, 0, 32, new HashSet<byte> { 0x4D }, none).Count == 0
            && Dongles.MchoseReads(0x1015, "MCHOSE G98 V3 2.4G", 0xFF81, 1, 0, 32, new HashSet<byte> { 0x4E }, none).Count == 0);
    }

    private static void KeyboardsAndBy(Action<string, bool> check)
    {
        var none = new HashSet<byte>();
        // Regression (#291): 3033 Config (K87S/G87 V2/K99 V3 & cables); command 03 (getInfo, firmware) is never asked.
        var k87sBat = Bytes("AA 05 00 88 38 00 00 00 50 00 AA BB 01 01 00 E1 0E 50 00 00 00 00 B6 4D 4D 00 00 00 FF 00 00 00 00 0A 00 01 01 FF 00 00 35 00 02 0A 00 01 01 00 FF FF FF 00 10 10 10 10 10 10 10 10 10 10 10 10");
        var k87sChg = Bytes("AA 05 00 08 38 00 00 00 50 00 AA BB 01 01 00 E1 0E 50 00 00 00 00 B6 4D 4D 00 00 00 FF 00 00 00 00 0A 00 01 01 FF 00 00 B5 00 02 0A 00 01 01 00 FF FF FF 00 10 10 10 10 10 10 10 10 10 10 10 10");
        var k87sProf1 = Bytes("AA 05 00 08 38 40 00 00 50 00 AA BB 01 01 00 01 06 64 00 00 01 00 FF 00 00 00 00 00 FF 00 00 00 03 64 00 01 01 FF 00 00 35 00 01 06 00 01 01 00 FF FF FF 00 11 11 11 11 11 11 11 11 11 11 11 11");
        check("MCHOSE 3033 Config (#291, K99 V3 included): 1:0 collection, profile 0/1 & checksum validation, cable IDs",
            Dongles.MchoseConfigRequest().SequenceEqual(Bytes("00 55 05 00 38 38 00 00 00").Concat(new byte[56]))
            && Dongles.MchoseReads(0x3033, "MCHOSE K87S 2.4G", 0x0001, 0x0000, 0, 65, new HashSet<byte> { 0x00 }, none).SequenceEqual([Dongles.MchoseRead.Config])
            && Dongles.MchoseReads(0x200E, "MCHOSE K87S", 0x0001, 0x0000, 0, 65, new HashSet<byte> { 0x00 }, none).SequenceEqual([Dongles.MchoseRead.Config])
            && Dongles.MchoseReads(0x3033, "MCHOSE K87S 2.4G", 0x0001, 0x0006, 0, 65).Count == 0
            && Dongles.MchoseConfig(k87sBat) == new BatteryRead(53) && Dongles.MchoseConfig(k87sChg) == new BatteryRead(53, true)
            && Dongles.MchoseConfig(k87sProf1) is null && Dongles.MchoseConfig([.. k87sBat[..3], 0x89, .. k87sBat[4..]]) is null
            && Dongles.MchoseConfig(Dongles.MchoseConfigRequest()[1..]) is null
            && Dongles.MchoseReads(0x3033, "MCHOSE K99 V3 2.4G", 0x0001, 0x0000, 0, 65, new HashSet<byte> { 0x00 }, none).SequenceEqual([Dongles.MchoseRead.Config])
            && Dongles.MchoseReads(0x2020, "MCHOSE K99 V3", 0x0001, 0x0000, 0, 65, new HashSet<byte> { 0x00 }, none).SequenceEqual([Dongles.MchoseRead.Config]));

        // BY flags, 41E4:2001/2004 (#387 G98 V2), 3837:201B, and 41E4 identity.
        check("MCHOSE BY flags, 41E4 keyboards (#387 G98 V2), 3837:201B & identity",
            Dongles.ByFlags(52, 0x10, true) == new BatteryRead(52, true) && Dongles.ByFlags(100, 0x10, true) == new BatteryRead(100)
            && Dongles.ByFlags(52, 0x10, false) == new BatteryRead(52) && Dongles.ByFlags(52, 0x20, true) is null && Dongles.ByFlags(52, 0x02, true) is null
            && Dongles.MchoseKeyboardRequest().SequenceEqual(Bytes("134A0100" + new string('0', 30) + "5E"))
            && Dongles.MchoseKeyboardBattery(Summed(0x13, 0x4A, 0x01, 0x00, 0x02, 0x34, 0x10), true) == new BatteryRead(52, true)
            && Dongles.MchoseKeyboardBattery(Summed(0x13, 0x4A, 0x01, 0x00, 0x02, 0x64, 0x10), true) == new BatteryRead(100)
            && Dongles.MchoseKeyboardBattery(Summed(0x13, 0x4A, 0x01, 0x00, 0x02, 0x64, 0x10), false) == new BatteryRead(100, true)
            && Dongles.MchoseKeyboardBattery(Summed(0x13, 0x4A, 0x01, 0x00, 0x02, 0x34, 0x30), true) is null
            && Dongles.MchoseKeyboardBattery(Dongles.MchoseKeyboardRequest(), true) is null
            && Dongles.Find(0x41E4, 0x2001, 0xFF02, "", 0, -1, 1, 20, 20, outputIds: new HashSet<byte> { 0x13 }) == Dongles.Protocol.MchoseKeyboard
            && Dongles.Find(0x41E4, 0x2004, 0xFF02, "MCHOSE 2.4G Wireless", 0, -1, 2, 20, 20, outputIds: new HashSet<byte> { 0x13 }) == Dongles.Protocol.MchoseKeyboard
            && Dongles.Find(0x41E4, 0x2001, 0xFF02, "", 0, -1, 1, 20, 20, outputIds: new HashSet<byte> { 0x06 }) is null
            && Dongles.MchoseReads(0x201B, "MCHOSE 2.4G Wireless-G87_V2", 0xFF02, 2, 0, 20, new HashSet<byte> { 0x13 }, none).SequenceEqual([Dongles.MchoseRead.By])
            && !Dongles.MchoseReads(0x3016, "", 0xFF02, 2, 0, 20, new HashSet<byte> { 0x13 }, none).Contains(Dongles.MchoseRead.By)
            && Dongles.AulaBattery(Summed(0x13, 0x4A, 0x01, 0x00, 0x02, 0x64, 0x10), "MCHOSE G75 Pro") == new BatteryRead(100)
            && Dongles.AulaBattery(Summed(0x13, 0x4A, 0x01, 0x00, 0x02, 0x55, 0x02), "MCHOSE G75 Pro") is null
            && Dongles.AulaBattery(Summed(0x13, 0x0A, 0x01, 0x00, 0x04, 0x05, 0x55, 0x10), "AULA F99 Pro") == new BatteryRead(0x55, true)
            && Dongles.AulaIdentity(Summed(0x13, 0x05, 0x01, 0x00, 0x0A, 0x03, 0x00, 0x00, 0x00, 0x02, 0x1C)) == ("MCHOSE G87", true)
            && Dongles.AulaIdentity(Summed(0x13, 0x05, 0x01, 0x00, 0x0A, 0x03, 0x00, 0x00, 0x00, 0x09, 0x99)) == (null, false)
            && Dongles.AulaIdentity(Dongles.AulaRequest(0x05)) is null);
    }

    private static void GmouseAndBeiyin(Action<string, bool> check)
    {
        var g3Req = Dongles.G3V2OnlineRequest();
        var g7max = BrandFamilyTests.Shape(0x41E4, 0x1204, 0xFF00, 1, input: 0, output: 0, feature: 64, featureIds: [0x03]);
        check("MCHOSE Gmouse, G3 V2 online, G7 cable name guard, G7 MAX Beiyin and A5 Pro/AX5 0x83",
            Dongles.GmouseRequest()[..9].SequenceEqual(new byte[] { 0x00, 0x55, 0x30, 0xA5, 0x0B, 0x2E, 0x01, 0x01, 0x01 })
            && Dongles.GmouseBattery(Bytes("aa 30 a5 0b 0a 01 01 01 2e 00 00 00")) == new BatteryRead(46)
            && Dongles.GmouseBattery(Bytes("00 aa 30 a5 3c 0a 01 01 01 2e 01 00")) == new BatteryRead(46, true)
            && Dongles.GmouseBattery(Bytes("aa 30 a5 0b 0a 01 01 01 00 01 00 00")) is null && Dongles.GmouseBattery(Dongles.GmouseRequest()) is null
            && Dongles.Find(0xA8A5, 0x2255, 0xFF01, "", 0, 2, 0x0010, 65, 65, outputIds: new HashSet<byte> { 0x00 }) == Dongles.Protocol.Gmouse
            && Dongles.Find(0xA8A4, 0x2255, 0xFF01, "MCHOSE G7", 0, 1, 0x0010, 65, 65) == Dongles.Protocol.Gmouse
            && Dongles.Find(0xA8A4, 0x2255, 0xFF01, "MCHOSE G7 MAX", 0, 1, 0x0010, 65, 65) is null
            && Dongles.Find(0xA8A4, 0x2255, 0xFF01, "X23", 0, 1, 0x0010, 65, 65) is null
            && g3Req.Length == 65 && g3Req[..3].SequenceEqual(new byte[] { 0x00, 0x55, 0xED }) && Dongles.MchoseG3V2 == 0x4245
            && Dongles.G3V2Online(Bytes("AA ED 00 00 00 00 00 00 02 00")) == 2 && Dongles.G3V2Online(Bytes("00 AA ED 00 00 00 00 00 00 00")) == 0
            && Dongles.G3V2Online(g3Req) is null
            && BrandFamilies.Find(g7max) is { Family.Brand: "MCHOSE G7 MAX", Ways.Count: 1 }
            && BrandFamilies.Find(g7max with { Product = 0x1001 }) is { Family.Brand: "MCHOSE G7 MAX" }
            && BrandFamilies.Find(g7max with { Product = 0x1102 }) is null && BrandFamilies.Find(g7max with { UsagePage = 0xFF01 }) is null
            && Dongles.Find(0x2023, 0xF024, 0xFFFF, "", 65, 2, 1, 0, 0) == Dongles.Protocol.F83
            && Dongles.Find(0x2023, 0xF024, 0xFFFF, "", 65, 1, 1, 0, 0) is null && Dongles.Twins.Contains(("2023:F024", "2023:F026")));
    }

    private static void HeadsetsAndInput55Safety(Action<string, bool> check)
    {
        var audio = Bytes("55 AA 01 00 03 00 01 0B 01 CD 00 00 00");
        var checksummed = Bytes("55 AA 01 01 03 00 01 0B 01 4D 00 00 00");
        checksummed[10] = (byte)(1 ^ 3 ^ 0 ^ 1 ^ 0x0B ^ 1 ^ 0x4D);
        check("MCHOSE 0x55 status, 0x55 AA framed audio, V9 Turbo+/X9 headset states, and 6008 light-control exclusion",
            Dongles.MchoseStatus([0x55, 0x65, 40, 2]) == new BatteryRead(40) && Dongles.MchoseStatus([0x55, 0x65, 40, 3]) == new BatteryRead(40, true)
            && Dongles.MchoseStatus([0x55, 0x65, 100, 4]) == new BatteryRead(100) && Dongles.MchoseStatus([0x55, 0x65, 0, 26]) == new BatteryRead(null, Asleep: true)
            && Dongles.MchoseStatus(Dongles.MchoseStatusRequest()) is null
            && Dongles.MchoseAudio(audio) == new BatteryRead(77, true) && Dongles.MchoseAudio(checksummed) == new BatteryRead(77)
            && Dongles.MchoseAudio(Bytes("55 AA 01 00 03 00 01 0B 00 4D 00 00")) == new BatteryRead(null, Asleep: true)
            && Dongles.MchoseAudio(Bytes("55 AA 01 01 03 00 01 0B 01 4D 00 00")) is null && Dongles.MchoseAudio(Dongles.MchoseAudioRequest()) is null
            && Dongles.MchoseStatusHeadsets.SetEquals([0x600A, 0x6045])
            && Dongles.MchoseHeadsetStatus(Bytes("55 65 50 02")) == new BatteryRead(80)
            && Dongles.MchoseHeadsetStatus(Bytes("55 65 50 00")) == new BatteryRead(null, true)
            && Dongles.MchoseHeadsetStatus(Bytes("55 65 50 03")) == new BatteryRead(null, true)
            && Dongles.MchoseHeadsetStatus(Bytes("55 65 00 1A")) == new BatteryRead(null, Asleep: true)
            && Dongles.MchoseHeadsetStatus(Bytes("55 65 64 04")) is null && Dongles.MchoseHeadsetStatus(Dongles.MchoseStatusRequest()) is null
            && Dongles.MchoseReads(0x6008, "V9 Turbo", 0xFF00, 1, 0, 64).Count == 0
            && Dongles.MchoseKind(0x6011, "") == DeviceKind.Headphones && Dongles.MchoseKind(0x60C4, "") == DeviceKind.Speaker
            && Dongles.MchoseKind(0x6011, "", legacy: true) is null && Dongles.MchoseKind(0x600A, "", legacy: true) == DeviceKind.Headphones);

        var input55 = new HashSet<byte> { 0x55 };
        var v9 = BrandFamilyTests.Shape(0x291D, 0x385D, 0xFF90, 1, outputIds: [], name: "MCHOSE V9 PRO") with { InputIds = input55 };
        var v9Longer = v9 with { Name = "MCHOSE V9 PRO Receiver" };
        var g9 = BrandFamilyTests.Shape(0x291D, 0x385D, 0xFF90, 1, outputIds: [0x55], name: "MCHOSE G9 PRO");
        check("MCHOSE V9 PRO & G9 PRO: exact-name 04 rule, charging/asleep states, and S9 PRO/wrong-page exclusions",
            BrandFamilies.Find(v9) is { Family.Brand: "MCHOSE V9 Pro", Ways: [var v9Way] } && v9Way.Name == "mchose.v9pro"
            && BrandFamilies.Find(g9) is { Family.Brand: "MCHOSE V9 Pro", Ways.Count: 1 }
            && BrandFamilies.Find(v9 with { Name = "MCHOSE G9 PRO" }) is { Ways.Count: 0 }
            && BrandFamilies.Find(g9 with { Name = "MCHOSE S9 PRO" }) is null && BrandFamilies.Find(v9 with { UsagePage = 0xFF00 }) is null
            && MchoseV9Pro.Battery(Bytes("55 65 3C 00"), true) == new BatteryRead(60, true)
            && MchoseV9Pro.Battery(Bytes("55 65 55 03"), true) == new BatteryRead(null, true)
            && MchoseV9Pro.Battery(Bytes("55 65 14 02"), true) == new BatteryRead(20)
            && MchoseV9Pro.Battery(Bytes("55 65 50 1A"), true) == new BatteryRead(null, Asleep: true)
            && MchoseV9Pro.Battery(Bytes("55 65 00 02"), true) == new BatteryRead(null, Asleep: true)
            && v9Way.Parse(Bytes("55 65 64 04")) == new BatteryRead(100)
            && BrandFamilies.Find(v9Longer)!.Value.Ways[0].Parse(Bytes("55 65 64 04")) is null
            && MchoseV9Pro.G9Battery(Bytes("55 65 64 04")) is null && MchoseV9Pro.Battery(MchoseV9Pro.Request(), true) is null);

        // Safety guard: report 0x55 listed as input alone opens 55 65 only on headsets without foreign output IDs (never mouse/keyboard).
        check("Report 0x55 input-only safety guard: allowed for headset families without foreign output IDs, blocked for mice/keyboards",
            BrandFamilies.Find(BrandFamilyTests.Shape(0x373B, 0x1262, 0xFF90, 1, outputIds: []) with { InputIds = input55 }) is { Family.Brand: "ATK Headset", Ways.Count: 1 }
            && BrandFamilies.Find(BrandFamilyTests.Shape(0x3142, 0x00C3, 0xFF90, 1, outputIds: []) with { InputIds = input55 }) is { Family.Brand: "FIFINE", Ways.Count: 1 }
            && BrandFamilies.Find(BrandFamilyTests.Shape(0x36F9, 0xF008, 0xFF90, 1, outputIds: []) with { InputIds = input55 }) is { Family.Brand: "XIBERIA", Ways.Count: 1 }
            && BrandFamilies.Find(BrandFamilyTests.Shape(0x38A6, 0x001D, 0xFF90, 1, outputIds: [], name: "AULA-A9") with { InputIds = input55 }) is { Family.Brand: "AULA headset", Ways.Count: 1 }
            && BrandFamilies.Find(BrandFamilyTests.Shape(0x20F8, 0xA962, 0xFF90, 1, outputIds: []) with { InputIds = input55 }) is { Family.Brand: "ZhuAudio C-Media", Ways.Count: 1 }
            && BrandFamilies.Find(BrandFamilyTests.Shape(0x36F9, 0xF008, 0xFF90, 1, outputIds: [0x41]) with { InputIds = input55 }) is { Ways.Count: 0 }
            && BrandFamilies.Find(BrandFamilyTests.Shape(0x36F9, 0xF008, 0xFF90, 1, outputIds: [])) is { Ways.Count: 0 }
            && Dongles.MchoseReads(0x600D, "V9 Turbo", 0xFF00, 1, 0, 64, new HashSet<byte>(), new HashSet<byte>(), input55).SequenceEqual([Dongles.MchoseRead.Audio, Dongles.MchoseRead.Status])
            && Dongles.MchoseReads(0x600D, "V9 Turbo", 0xFF00, 1, 0, 64, new HashSet<byte> { 0x41 }, new HashSet<byte>(), input55).Count == 0
            && Dongles.MchoseReads(0x4011, "MCHOSE K99 Keyboard", 0xFF70, 0x71, 0, 64, new HashSet<byte>(), new HashSet<byte>(), input55).Count == 0
            && Dongles.MchoseReads(0x100B, "MCHOSE A7 V2 Ultra Mouse", 0xFF01, 1, 0, 64, new HashSet<byte>(), new HashSet<byte>(), input55).Count == 0
            && Dongles.MchoseReads(0x100B, "2.4G Receiver", 0xFF01, 1, 0, 64, new HashSet<byte>(), new HashSet<byte>(), input55).SequenceEqual([Dongles.MchoseRead.Audio]));
    }
}
