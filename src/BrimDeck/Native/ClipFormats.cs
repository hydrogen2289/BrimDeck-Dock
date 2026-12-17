using System.IO;
using System.Text;
using System.Windows;

namespace BrimDeck.Native;

// Registered formats with standalone, byte-backed content. Never replay OLE bookkeeping, links to live
// objects, file operations or arbitrary private handles. Numeric format IDs are local to a Windows session.
internal sealed class ClipFormats
{
    private static readonly HashSet<string> Supported = new(StringComparer.OrdinalIgnoreCase)
    {
        DataFormats.Html, DataFormats.Rtf, "Rich Text Format Without Objects",
        "Biff12", "Biff8", "Biff5", "XML Spreadsheet", "Csv",
        "chromium/x-web-custom-data", "image/svg+xml", "PNG", "image/png"
    };

    private const int MaxBytes = 16 * 1024 * 1024;
    private readonly Dictionary<string, byte[]> _values = new(StringComparer.OrdinalIgnoreCase);
    private int _remaining = MaxBytes;
    public bool Empty => _values.Count == 0;

    // Keep source order among rich formats. Always leave Unicode text as the last fallback.
    public void Add(string name, Func<int, byte[]?> read)
    {
        if (_remaining == 0 || !Supported.Contains(name) || _values.ContainsKey(name)) return;
        if (read(_remaining) is not { Length: > 0 } bytes || bytes.Length > _remaining) return;
        _values.Add(name, bytes);
        _remaining -= bytes.Length;
    }

    public void Apply(DataObject data)
    {
        foreach (var (name, bytes) in _values)
            data.SetData(name, new MemoryStream(bytes, writable: false), false);
    }

    public static ClipFormats FromText(string html, string rtf)
    {
        var formats = new ClipFormats();
        if (html.Length > 0) formats.Add(DataFormats.Html, _ => Encoding.UTF8.GetBytes(html + '\0'));
        if (rtf.Length > 0) formats.Add(DataFormats.Rtf, _ => Encoding.UTF8.GetBytes(rtf + '\0'));
        return formats;
    }

    // The format names are short ASCII strings. Check both lengths before allocating, even on a truncated file.
    public void Write(Stream stream)
    {
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        writer.Write("BDF1"u8);
        writer.Write((byte)_values.Count);
        foreach (var (name, bytes) in _values)
        {
            writer.Write((byte)name.Length);
            writer.Write(Encoding.ASCII.GetBytes(name));
            writer.Write(bytes.Length);
            writer.Write(bytes);
        }
    }

    public static ClipFormats Read(Stream stream)
    {
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        var formats = new ClipFormats();
        if (!reader.ReadBytes(4).AsSpan().SequenceEqual("BDF1"u8)) return formats;
        int count = reader.ReadByte();
        if (count > Supported.Count) return formats;
        for (int i = 0; i < count; i++)
        {
            string name = Encoding.ASCII.GetString(reader.ReadBytes(reader.ReadByte()));
            int length = reader.ReadInt32();
            if (length <= 0 || length > formats._remaining || length > stream.Length - stream.Position) return new();
            formats.Add(name, _ => reader.ReadBytes(length));
            if (formats._values.Count != i + 1) return new();
        }
        return formats;
    }
}
