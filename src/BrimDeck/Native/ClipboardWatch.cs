using System.Buffers.Binary;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using BrimDeck.Core;

namespace BrimDeck.Native;

// What one copy held, as read from the clipboard: text with its rich forms, or a picture encoded as PNG.
// Source: the name of the application that copied; SourcePath: its program file, when it can be told.
internal sealed record ClipCopy(string Text, string Html, byte[]? Png, int PixelWidth, int PixelHeight, string Source, string SourcePath = "", uint Sequence = 0);

// Tells when the clipboard changes (AddClipboardFormatListener on a message-only window) and reads what was copied. Multiple
// listeners (history and sync) share one underlying watcher hub so each clipboard change is read and inspected once. Copies
// marked as private by password managers and by Windows' own history settings are not read at all.
internal sealed class ClipboardWatch : IDisposable
{
    private static Hub? _hub;
    private readonly Action<ClipCopy, ClipFormats> _copied;
    private readonly bool _history;
    private readonly Func<string, bool> _excluded;
    private uint _ignored;
    private bool _disposed;

    private static readonly uint ExcludeFormat = RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing");
    private static readonly uint HistoryFormat = RegisterClipboardFormat("CanIncludeInClipboardHistory");
    private static readonly string[] PngFormats = ["PNG", "image/png"];
    private static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    public ClipboardWatch(Action<ClipCopy> copied, Func<string, bool> excluded)
        : this((copy, _) => copied(copy), excluded) { _history = false; }

    public ClipboardWatch(Action<ClipCopy, ClipFormats> copied, Func<string, bool> excluded)
    {
        _history = true;
        _copied = copied; _excluded = excluded;
        _ignored = GetClipboardSequenceNumber();
        _hub ??= new Hub();
        _hub.Add(this);
    }

    // The clipboard as BrimDeck itself just set it, to paste: not recorded as a new copy for this listener.
    public void IgnoreCurrent() => _ignored = GetClipboardSequenceNumber();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_hub is { } hub && hub.Remove(this)) { hub.Dispose(); _hub = null; }
    }

    private sealed class Hub : IDisposable
    {
        private readonly HwndSource _window;
        private readonly DispatcherTimer _read = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(80) };
        private readonly List<ClipboardWatch> _subscribers = [];
        private uint _seen;
        private int _tries;
        private bool _disposed;

        public Hub()
        {
            // HWND_MESSAGE: a window that only receives messages.
            _window = new HwndSource(new HwndSourceParameters("BrimDeck.ClipboardWatch") { ParentWindow = new IntPtr(-3), WindowStyle = 0, Width = 0, Height = 0 });
            _window.AddHook(Hook);
            if (!AddClipboardFormatListener(_window.Handle)) { int error = Marshal.GetLastWin32Error(); _window.Dispose(); throw new Win32Exception(error); }
            _seen = GetClipboardSequenceNumber();
            _read.Tick += (_, _) => Read();
        }

        public void Add(ClipboardWatch subscriber) => _subscribers.Add(subscriber);
        public bool Remove(ClipboardWatch subscriber) { _subscribers.Remove(subscriber); return _subscribers.Count == 0; }

        private IntPtr Hook(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (message == 0x031D && !_disposed) { _tries = 0; _read.Stop(); _read.Start(); } // WM_CLIPBOARDUPDATE
            return IntPtr.Zero;
        }

        private void Read()
        {
            _read.Stop();
            if (_disposed || _subscribers.Count == 0) return;
            uint sequence = GetClipboardSequenceNumber();
            if (sequence == _seen) return;
            var active = _subscribers.ToArray();
            bool anyInterested = false;
            foreach (var sub in active) if (sub._ignored != sequence) { anyInterested = true; break; }
            if (!anyInterested) { _seen = sequence; return; }
            try
            {
                if (Private()) { _seen = sequence; return; }
                var (source, path) = Owner();
                var interested = active.Where(sub => sub._ignored != sequence && (source.Length == 0 || !sub._excluded(source))).ToArray();
                if (interested.Length == 0) { _seen = sequence; return; }
                var copy = ReadCopy(source, path, sequence, interested.Any(sub => !sub._history));
                // Keep binary formats local to the history, out of the sync queues and RecentCopies.
                var formats = copy is not null && interested.Any(sub => sub._history)
                    ? ReadFormats(copy.Png is not null, sequence) : new ClipFormats();
                // A newer copy arrived while this one was read: read again for that one.
                if (GetClipboardSequenceNumber() != sequence) { Retry(); return; }
                _seen = sequence;
                if (copy is null) return;
                RecentCopies.Remember(copy);
                foreach (var sub in interested)
                {
                    if (sub._disposed || sub._ignored == sequence) continue;
                    sub._copied(copy, formats);
                }
            }
            catch (Exception error) when (error is ExternalException or IOException or ArgumentException or InvalidOperationException or NotSupportedException or OutOfMemoryException)
            { Retry(); }
        }
        private void Retry() { if (++_tries < 4) _read.Start(); else _seen = GetClipboardSequenceNumber(); }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true; _read.Stop();
            RemoveClipboardFormatListener(_window.Handle); _window.RemoveHook(Hook); _window.Dispose();
        }
    }

    private static ClipCopy? ReadCopy(string source, string path, uint sequence, bool sync)
    {
        var data = Clipboard.GetDataObject();
        if (data is null) return null;
        // Files copied in the Explorer belong on the file transfer, not in the clipboard's history.
        if (data.GetDataPresent(DataFormats.FileDrop, false)) return null;
        string text = Text(data, DataFormats.UnicodeText) ?? "";
        if (text.Trim().Length == 0 && Picture(data) is { } picture)
            return new ClipCopy("", "", picture.Png, picture.Width, picture.Height, source, path, sequence);
        if (text.Trim().Length == 0 || text.Length > Shelf.MaxText) return null;
        return new ClipCopy(text, sync ? Text(data, DataFormats.Html) ?? "" : "", null, 0, 0, source, path, sequence);
    }

    // Read the original bytes, including CF_HTML byte offsets, RTF code pages and embedded binary data.
    private static ClipFormats ReadFormats(bool picture, uint sequence)
    {
        var formats = new ClipFormats();
        if (!OpenClipboard(IntPtr.Zero)) throw new ExternalException("The clipboard is busy.");
        try
        {
            if (GetClipboardSequenceNumber() != sequence) return formats;
            var name = new System.Text.StringBuilder(256);
            for (uint id = EnumClipboardFormats(0); id != 0; id = EnumClipboardFormats(id))
            {
                if (id < 0xC000 || GetClipboardFormatName(id, name, name.Capacity) == 0) continue;
                string format = name.ToString();
                // Pictures have their own PNG already. A copied cell range can offer both text and a picture.
                if (picture && PngFormats.Contains(format, StringComparer.OrdinalIgnoreCase)) continue;
                formats.Add(format, limit => ReadBytes(GetClipboardData(id), limit));
            }
        }
        finally { CloseClipboard(); }
        return formats;
    }

    internal static byte[]? ReadBytes(IntPtr handle, int limit)
    {
        if (handle == IntPtr.Zero) return null;
        ulong size = GlobalSize(handle).ToUInt64();
        if (size == 0 || size > (ulong)limit) return null;
        var memory = GlobalLock(handle);
        if (memory == IntPtr.Zero) return null;
        try
        {
            var bytes = new byte[(int)size];
            Marshal.Copy(memory, bytes, 0, bytes.Length);
            return bytes;
        }
        finally { GlobalUnlock(handle); }
    }
    private static string? Text(IDataObject data, string format)
    {
        if (!data.GetDataPresent(format, false)) return null;
        return data.GetData(format, false) switch
        {
            string text when text.Length <= Shelf.MaxText => text,
            MemoryStream stream when stream.Length <= Shelf.MaxText => System.Text.Encoding.UTF8.GetString(stream.ToArray()).TrimEnd('\0'),
            _ => null
        };
    }
    // The largest picture kept, in pixels and as PNG bytes.
    private const int MaxSide = 8192, MaxPixels = 16_777_216, MaxBytes = 32 * 1024 * 1024;
    internal static (byte[] Png, int Width, int Height)? Picture(IDataObject data)
    {
        foreach (var format in PngFormats)
        {
            if (!data.GetDataPresent(format, false) || data.GetData(format, false) is not MemoryStream stream || stream.Length is < 33 or > MaxBytes) continue;
            var bytes = stream.ToArray();
            if (!TryReadPngHeader(bytes, out int width, out int height)) continue;
            if (width is <= 0 or > MaxSide || height is <= 0 or > MaxSide || (long)width * height > MaxPixels) return null;
            return (bytes, width, height);
        }
        BitmapSource? image = data.GetDataPresent(DataFormats.Bitmap) ? data.GetData(DataFormats.Bitmap) as BitmapSource : null;
        if (image is null || image.PixelWidth is <= 0 or > MaxSide || image.PixelHeight is <= 0 or > MaxSide || (long)image.PixelWidth * image.PixelHeight > MaxPixels) return null;
        image = Opaque(image);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(image));
        using var output = new MemoryStream(); encoder.Save(output);
        return output.Length > MaxBytes ? null : (output.ToArray(), image.PixelWidth, image.PixelHeight);
    }
    private static bool TryReadPngHeader(ReadOnlySpan<byte> bytes, out int width, out int height)
    {
        width = height = 0;
        if (bytes.Length < 33 || !bytes.StartsWith(PngSignature)) return false;
        if (BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(8, 4)) != 13) return false;
        if (!bytes.Slice(12, 4).SequenceEqual("IHDR"u8)) return false;
        width = BinaryPrimitives.ReadInt32BigEndian(bytes.Slice(16, 4));
        height = BinaryPrimitives.ReadInt32BigEndian(bytes.Slice(20, 4));
        return true;
    }
    // Screenshots copied only as a bitmap are read with every pixel's alpha at 0, which would show black and paste as fully
    // transparent: such a picture is taken as opaque. The pixels are read a band of rows at a time, up to the first one that is
    // not transparent: an ordinary picture is told by its first band, without a copy of all of it (64 MB for the largest kept).
    private static BitmapSource Opaque(BitmapSource image)
    {
        if (image.Format != PixelFormats.Bgra32) return image;
        int stride = image.PixelWidth * 4, rows = Math.Clamp(65536 / stride, 1, image.PixelHeight);
        var band = new byte[stride * rows];
        for (int top = 0; top < image.PixelHeight; top += rows)
        {
            int height = Math.Min(rows, image.PixelHeight - top);
            image.CopyPixels(new Int32Rect(0, top, image.PixelWidth, height), band, stride, 0);
            for (int i = 3, end = stride * height; i < end; i += 4) if (band[i] != 0) return image;
        }
        return new FormatConvertedBitmap(image, PixelFormats.Bgr32, null, 0);
    }

    // ExcludeClipboardContentFromMonitorProcessing present, or CanIncludeInClipboardHistory set to 0: the copy asks not to be kept.
    private static bool Private()
    {
        if (IsClipboardFormatAvailable(ExcludeFormat)) return true;
        if (!IsClipboardFormatAvailable(HistoryFormat)) return false;
        if (!OpenClipboard(IntPtr.Zero)) throw new ExternalException("The clipboard is busy.");
        try
        {
            var handle = GetClipboardData(HistoryFormat);
            if (handle == IntPtr.Zero || GlobalSize(handle).ToUInt64() < 4) return true;
            var memory = GlobalLock(handle);
            if (memory == IntPtr.Zero) return true;
            try { return Marshal.ReadInt32(memory) == 0; } finally { GlobalUnlock(handle); }
        }
        finally { CloseClipboard(); }
    }
    private static (string Name, string Path) Owner()
    {
        var owner = GetClipboardOwner();
        if (owner == IntPtr.Zero) return ("", "");
        GetWindowThreadProcessId(owner, out uint pid);
        return pid == 0 ? ("", "") : AppIdentity.NameAndPath((int)pid);
    }

    [DllImport("user32", SetLastError = true)] private static extern bool AddClipboardFormatListener(IntPtr hwnd);
    [DllImport("user32")] private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);
    [DllImport("user32")] internal static extern uint GetClipboardSequenceNumber();
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern uint RegisterClipboardFormat(string name);
    [DllImport("user32")] private static extern uint EnumClipboardFormats(uint format);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern int GetClipboardFormatName(uint format, System.Text.StringBuilder name, int length);
    [DllImport("user32")] private static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32")] private static extern bool OpenClipboard(IntPtr hwnd);
    [DllImport("user32")] private static extern bool CloseClipboard();
    [DllImport("user32")] private static extern IntPtr GetClipboardData(uint format);
    [DllImport("user32")] private static extern IntPtr GetClipboardOwner();
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
    [DllImport("kernel32")] private static extern UIntPtr GlobalSize(IntPtr memory);
    [DllImport("kernel32")] private static extern IntPtr GlobalLock(IntPtr memory);
    [DllImport("kernel32")] private static extern bool GlobalUnlock(IntPtr memory);
}
