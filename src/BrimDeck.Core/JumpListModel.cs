using System.Text;

namespace BrimDeck.Core;

// One entry of an .automaticDestinations-ms file's DestList stream: its id (also the name of the stream holding its
// shell link), how often and how recently it was used, its pin position (-1 when not pinned) and its title.
public readonly record struct JumpDestEntry(ulong EntryId, uint AccessCount, ulong LastAccess, int PinPosition, string Label);

// The pure parts of Windows Jump List reading (PixelPerch taskbar/jumplist.rs): the AppID hash that names the
// destination files, the DestList parser, label clean-up and the raw-URI test. Kept free of COM so they can be tested.
public static class JumpListModel
{
    private const ulong Crc64Poly = 0x92C64265D32139A4;

    // Windows' AppID CRC-64 hash: reflected polynomial 0x92C64265D32139A4, initial value ulong.MaxValue, no final
    // XOR, over the uppercase UTF-16LE bytes, as lower-case hex without leading zeros.
    public static string AppIdHash(string appId)
    {
        ulong crc = ulong.MaxValue;
        foreach (char unit in appId.ToUpperInvariant())
        {
            foreach (byte b in new[] { (byte)unit, (byte)(unit >> 8) })
            {
                crc ^= b;
                for (int bit = 0; bit < 8; bit++)
                    crc = (crc & 1) != 0 ? (crc >> 1) ^ Crc64Poly : crc >> 1;
            }
        }
        return crc.ToString("x");
    }

    // Parses the DestList stream of an .automaticDestinations-ms compound file: version 1 (Windows 7/8) and
    // version >= 2 (Windows 10/11, up to 6). Entries that would run past the buffer stop the parse.
    public static List<JumpDestEntry> ParseDestList(ReadOnlySpan<byte> bytes)
    {
        var list = new List<JumpDestEntry>();
        if (bytes.Length < 32) return list;
        uint version = U32(bytes, 0), count = U32(bytes, 4);
        int pos = 32, prefix = version <= 1 ? 112 : 128;
        for (uint i = 0; i < count; i++)
        {
            if ((long)pos + prefix + 2 > bytes.Length) break;
            ulong entryId = U64(bytes, pos + 88);
            float access = BitConverter.Int32BitsToSingle((int)U32(bytes, pos + 96));
            uint accessCount = (uint)Math.Max(0, access);
            ulong lastAccess = U64(bytes, pos + 100);
            int pin = (int)U32(bytes, pos + 108);
            int chars = U16(bytes, pos + prefix);
            long strStart = (long)pos + prefix + 2, strEnd = strStart + chars * 2L;
            if (strEnd > bytes.Length) break;
            long next;
            if (version <= 1) next = strEnd;
            else
            {
                if (strEnd + 4 > bytes.Length) break;
                uint extra = U32(bytes, (int)strEnd);
                next = strEnd + 4 + extra;
            }
            if (next > bytes.Length) break;
            string label = Utf16(bytes.Slice((int)strStart, (int)(strEnd - strStart)));
            list.Add(new JumpDestEntry(entryId, accessCount, lastAccess, pin, label));
            pos = (int)next;
        }
        return list;
    }

    // DestList entries split the way Windows orders them: Pinned by pin position, the rest by recency for Recent and
    // by use count (then recency) for Frequent.
    public static (List<JumpDestEntry> Pinned, List<JumpDestEntry> Recent, List<JumpDestEntry> Frequent) SplitDestList(IReadOnlyList<JumpDestEntry> entries) =>
    (
        [.. entries.Where(e => e.PinPosition >= 0).OrderBy(e => e.PinPosition)],
        [.. entries.Where(e => e.PinPosition < 0).OrderByDescending(e => e.LastAccess)],
        [.. entries.Where(e => e.PinPosition < 0).OrderByDescending(e => e.AccessCount).ThenByDescending(e => e.LastAccess)]
    );

    // A full drive or UNC path shown as just its last part; anything else trimmed as it is.
    public static string CleanLabel(string raw)
    {
        string trimmed = raw.Trim();
        bool drive = trimmed.Length >= 3 && char.IsAsciiLetter(trimmed[0]) && trimmed[1] == ':' && trimmed[2] is '\\' or '/';
        if ((drive || trimmed.StartsWith(@"\\", StringComparison.Ordinal)) && Path.GetFileName(trimmed) is { Length: > 0 } name) return name;
        return trimmed;
    }

    // Whether a label is a raw URI (slack://..., tel:..., knownfolder:{...}) or shell CLSID (::{...}) rather than a
    // human-readable name: such labels are hidden.
    public static bool IsRawUri(string s)
    {
        string trimmed = s.Trim();
        if (trimmed.StartsWith("::{", StringComparison.Ordinal)) return true;
        if (trimmed.Any(char.IsWhiteSpace)) return false;
        int colon = trimmed.IndexOf(':');
        if (colon < 2 || colon == trimmed.Length - 1) return false;
        for (int i = 0; i < colon; i++)
        {
            char c = trimmed[i];
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('+' or '-' or '.')) return false;
        }
        return true;
    }

    private static ushort U16(ReadOnlySpan<byte> b, int at) => (ushort)(b[at] | b[at + 1] << 8);
    private static uint U32(ReadOnlySpan<byte> b, int at) => (uint)(b[at] | b[at + 1] << 8 | b[at + 2] << 16 | b[at + 3] << 24);
    private static ulong U64(ReadOnlySpan<byte> b, int at) => U32(b, at) | (ulong)U32(b, at + 4) << 32;
    private static string Utf16(ReadOnlySpan<byte> b)
    {
        var units = new List<char>(b.Length / 2);
        for (int i = 0; i + 1 < b.Length; i += 2)
        {
            char c = (char)(b[i] | b[i + 1] << 8);
            if (c == '\0') break;
            units.Add(c);
        }
        return new string([.. units]);
    }
}