using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using BrimDeck.Core;
using BrimDeck.Native;

namespace BrimDeck;

// The clipboard history and the file transfer, shared by every panel. Kept in the data folder beside settings.json: shelf.dat
// holds the entries as JSON, shelf\<id>.dat each picture as PNG and shelf\<id>.formats the original clipboard formats, which
// are read only to paste. Only the list is held in memory; pictures are read to be shown. Earlier versions encrypted both for the current Windows user
// (DPAPI); such files are still read, and the list is written plain at its next save. Encrypting the whole list took from a
// tenth of a second to seconds once it held thousands of entries, on the panel's thread, at every save.
internal enum PasteResult { Pasted, Copied, Elevated, Busy }

internal sealed class ShelfService : IDisposable
{
    private readonly string _folder, _file, _pictures;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _save;
    private ClipboardWatch? _watch;
    private bool _unreadable;
    // Kept in a folder the user chose (DataHome) that is not there now, such as a drive not plugged in: nothing is recorded or
    // saved, so no empty history is written over the one in that folder. It is looked for every half minute and read once back.
    private readonly bool _apart;
    private readonly DispatcherTimer _lookForFolder;
    public bool Offline { get; private set; }
    public event Action? OfflineChanged;
    public ShelfData Data { get; private set; } = new();
    // A copy was recorded, an entry changed, files were added: the panels show the page again.
    public event Action? Changed;
    // Only a successfully captured copy, never a history edit or replay.
    public event Action<ClipEntry>? CopyCaptured;
    // The category each column shows, null for "全部". It is one for every panel, as the entries are: chosen on one display, it
    // is the one shown on the others, so no display shows an empty category while another shows everything.
    public Guid? ClipTab { get; private set; }
    public Guid? FileTab { get; private set; }
    public event Action? TabChanged;
    public void ShowTab(ShelfSide side, Guid? category)
    {
        if ((side == ShelfSide.Clipboard ? ClipTab : FileTab) == category) return;
        if (side == ShelfSide.Clipboard) ClipTab = category; else FileTab = category;
        TabChanged?.Invoke();
    }
    private Func<DeckSettings> _settings = () => new();

    public ShelfService(string folder, Dispatcher dispatcher) : this(folder, dispatcher, false) { }
    public ShelfService(string folder, Dispatcher dispatcher, bool apart)
    {
        _folder = folder; _file = Path.Combine(folder, "shelf.dat"); _pictures = Path.Combine(folder, "shelf");
        _dispatcher = dispatcher; _apart = apart;
        _lookForFolder = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = TimeSpan.FromSeconds(30) };
        _lookForFolder.Tick += (_, _) => LookForFolder();
        _save = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = TimeSpan.FromMilliseconds(600) };
        _save.Tick += (_, _) => { _save.Stop(); Save(); };
        // The history kept past an exit is looked over every ten minutes for what has grown older than its length.
        _expire = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = TimeSpan.FromMinutes(10) };
        _expire.Tick += (_, _) => Expire(raise: true);
        Load();
    }
    private readonly DispatcherTimer _expire;
    private bool _applied;

    // Starts or stops recording as the settings ask, and keeps the history or lets it go with BrimDeck as they ask.
    public void Apply(DeckSettings settings)
    {
        bool first = !_applied, kept = !first && _settings().ClipboardKeepHistory;
        _settings = () => settings; _applied = true;
        // At the first settings: the history goes when BrimDeck exits, so after an exit that did not clear it (a crash, a forced
        // end) it goes now, unless it is kept; then only what has grown too old goes.
        if (first && !settings.ClipboardKeepHistory && !_unreadable && Shelf.History(Data) is { Count: > 0 } left) Remove(left, raise: false);
        if (settings.ClipboardKeepHistory) { Expire(raise: !first); _expire.Start(); } else _expire.Stop();
        // Kept from now on: the history copied before, not saved until now (Copied), is saved.
        if (settings.ClipboardKeepHistory && !kept && !first) QueueSave();
        bool record = settings.ClipboardPage && settings.ClipboardRecord;
        if (record && _watch is null)
        {
            try { _watch = new ClipboardWatch(Copied, name => ClipboardExclusions.Excludes(_settings().ClipboardExcluded, name)); }
            catch (System.ComponentModel.Win32Exception) { _watch = null; }
        }
        else if (!record && _watch is not null) { _watch.Dispose(); _watch = null; }
    }

    private (Guid Id, uint Sequence) _original;

    internal void Copied(ClipCopy copy, ClipFormats formats)
    {
        if (Offline) return;
        if (BrimDeck.Core.ClipboardSync.LanClipboardLink.ContainsInvitation(copy.Text)) return;
        var now = DateTimeOffset.Now;
        ClipEntry entry;
        bool replaced = false;
        if (copy.Png is { } png)
        {
            if (Shelf.RecentPicture(Data, copy.PixelWidth, copy.PixelHeight, now) is { } recent && PictureBytes(recent.Id) is { } known && known.AsSpan().SequenceEqual(png))
            {
                _original = (recent.Id, copy.Sequence);
                WriteRich(recent.Id, formats);
                return;
            }
            if (CameBack(copy, png, now)) return;
            entry = new ClipEntry { Kind = ClipKind.Image, PixelWidth = copy.PixelWidth, PixelHeight = copy.PixelHeight, Copied = now, Source = copy.Source };
            if (!WritePicture(entry.Id, png)) return;
            Data.Clips.Insert(0, entry);
        }
        else
        {
            var incoming = new ClipEntry { Kind = Shelf.Classify(copy.Text), Text = copy.Text, Copied = now, Source = copy.Source };
            entry = Shelf.Add(Data, incoming);
            replaced = entry != incoming;
        }
        _original = (entry.Id, copy.Sequence);
        // A later plain copy of the same words must not bring back formatting from an older one.
        if (replaced || !formats.Empty) WriteRich(entry.Id, formats);
        RecentCopies.Store.Link(copy, entry.Id);
        // The categories whose rules it meets take it, the same text copied again too.
        ShelfRules.Apply(Data, entry);
        Changed?.Invoke();
        CopyCaptured?.Invoke(entry);
        // Unless the history is kept past an exit, it goes when BrimDeck exits and when it next starts, so a copy that is only history
        // has nothing to keep on disk: saving it turned the whole list into bytes, on this thread, after every copy. A picture
        // is saved all the same: its file is deleted with its entry, and a start after a forced end finds that entry only in the
        // saved list.
        if (_settings().ClipboardKeepHistory || entry.Kind == ClipKind.Image || Data.Kept(entry)) QueueSave();
    }

    // A picture an input method's own client wrote to the clipboard that is one copied here lately: with that client syncing
    // as well as BrimDeck, the service handed it back the copy BrimDeck sent. It is not a new copy: the entry it was stays,
    // brought back to the top. (The same text is one entry already: Shelf.Add.)
    private bool CameBack(ClipCopy copy, byte[] png, DateTimeOffset now)
    {
        if (!RecentCopies.FromInputMethod(copy.SourcePath) || !RecentCopies.Store.HasPicture(copy.PixelWidth, copy.PixelHeight)) return false;
        if (!RecentCopies.Store.FindPicture(copy.PixelWidth, copy.PixelHeight, known => PicturePixels.Same(known, png), out var id)) return false;
        if (Data.Clips.FirstOrDefault(clip => clip.Id == id) is { } same && Data.Clips.IndexOf(same) > 0)
        {
            Data.Clips.Remove(same);
            same.Copied = now;
            Data.Clips.Insert(0, same);
            Changed?.Invoke();
            QueueSave();
        }
        return true;
    }

    // html: the text's formatting in the clipboard's HTML form, when the other device sent it.
    internal void AcceptRemoteText(string text, string source, string html = "")
    {
        var formats = ClipFormats.FromText(html, "");
        var data = new DataObject();
        formats.Apply(data);
        data.SetText(text, TextDataFormat.UnicodeText);
        if (!Put(Synced(data))) throw new ExternalException("The clipboard is busy.");
        if (_settings().ClipboardRecord) Copied(new ClipCopy(text, html, null, 0, 0, source), formats);
    }

    internal static BitmapSource DecodeRemoteImage(BrimDeck.Core.ClipboardSync.LanPng png)
    {
        using var bytes = new MemoryStream(png.Bytes, writable: false);
        var frame = BitmapFrame.Create(bytes, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        if (frame.PixelWidth != png.Width || frame.PixelHeight != png.Height)
            throw new InvalidDataException("PNG dimensions do not match the frame.");
        frame.Freeze();
        return frame;
    }

    // What another device copied is marked, as it is put on this clipboard, as not for clipboard monitors: an input method
    // installed here and syncing by itself would otherwise take it for a copy made here and send it on, and with the same
    // on the other computer the content went round between the two without end (seen on 2026-11-16: WeType to here, Doubao
    // back). Windows' own clipboard history leaves it out as well; BrimDeck's history takes it directly.
    private static DataObject Synced(DataObject data)
    {
        data.SetData("ExcludeClipboardContentFromMonitorProcessing", new MemoryStream(new byte[4]), false);
        return data;
    }

    // A picture another device sent through an input method's service, as PNG or JPEG: read within the limits of a copied
    // picture, turned the way a photo's orientation says, and kept as PNG like every picture of the history.
    internal static (BrimDeck.Core.ClipboardSync.LanPng Png, BitmapSource Image) DecodeRemotePicture(byte[] encoded)
    {
        const int maxBytes = 32 * 1024 * 1024;
        using var input = new MemoryStream(encoded, writable: false);
        // The size is read from the header before any pixel is decoded.
        var header = BitmapDecoder.Create(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.None).Frames[0];
        if (header.PixelWidth is <= 0 or > BrimDeck.Core.ClipboardSync.LanPng.MaxSide || header.PixelHeight is <= 0 or > BrimDeck.Core.ClipboardSync.LanPng.MaxSide ||
            (long)header.PixelWidth * header.PixelHeight > BrimDeck.Core.ClipboardSync.LanPng.MaxPixels)
            throw new InvalidDataException("The picture is too large.");
        ushort orientation = 1;
        try { if ((header.Metadata as BitmapMetadata)?.GetQuery("/app1/ifd/{ushort=274}") is ushort value) orientation = value; }
        catch (Exception error) when (error is NotSupportedException or InvalidOperationException or ArgumentException) { }
        double angle = orientation switch { 3 => 180, 6 => 90, 8 => 270, _ => 0 };
        input.Position = 0;
        var loaded = BitmapDecoder.Create(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
        BitmapSource picture;
        if (angle == 0)
        {
            loaded.Freeze();
            picture = loaded;
        }
        else
        {
            var rotated = new TransformedBitmap(loaded, new System.Windows.Media.RotateTransform(angle));
            var cached = new CachedBitmap(rotated, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            cached.Freeze();
            picture = cached;
        }
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(picture));
        using var output = new MemoryStream(); encoder.Save(output);
        if (output.Length > maxBytes) throw new InvalidDataException("The picture is too large.");
        var png = new BrimDeck.Core.ClipboardSync.LanPng(output.ToArray(), picture.PixelWidth, picture.PixelHeight);
        return (png, picture);
    }

    // A copied picture for an input method's service: the PNG itself, or a JPEG when the PNG is larger than the service takes;
    // null when that is too large as well.
    internal static byte[]? EncodeForSync(byte[] png, int limit)
    {
        if (png.Length <= limit) return png;
        using var input = new MemoryStream(png, writable: false);
        var frame = BitmapDecoder.Create(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
        var encoder = new JpegBitmapEncoder { QualityLevel = 90 };
        encoder.Frames.Add(BitmapFrame.Create(new FormatConvertedBitmap(frame, System.Windows.Media.PixelFormats.Bgr24, null, 0)));
        using var output = new MemoryStream(); encoder.Save(output);
        return output.Length <= limit ? output.ToArray() : null;
    }

    internal bool AcceptRemoteImage(BrimDeck.Core.ClipboardSync.LanPng png, BitmapSource image, string source)
    {
        if (!Put(Synced(ImageData(png.Bytes, image)))) return false;
        if (_settings().ClipboardRecord) Copied(new ClipCopy("", "", png.Bytes, png.Width, png.Height, source), new ClipFormats());
        return true;
    }

    // The history kept past an exit that has grown older than its length goes (Shelf.Expired).
    private void Expire(bool raise)
    {
        var settings = _settings();
        if (!settings.ClipboardKeepHistory || _unreadable) return;
        if (Shelf.Expired(Data, settings.ClipboardKeepFor, DateTimeOffset.Now) is { Count: > 0 } gone) Remove(gone, raise);
    }

    public void Raise() => Changed?.Invoke();
    public void Edited() { Changed?.Invoke(); QueueSave(); }

    public void Remove(IEnumerable<ClipEntry> entries, bool raise = true)
    {
        var ids = new HashSet<Guid>();
        var filesToDelete = new List<string>();
        foreach (var entry in entries)
        {
            if (!ids.Add(entry.Id)) continue;
            if (entry.Kind == ClipKind.Image)
            {
                _pendingPictures.TryRemove(entry.Id, out _);
                _thumbs.Remove(entry.Id);
                filesToDelete.Add(PicturePath(entry.Id));
            }
            _pendingRich.TryRemove(entry.Id, out _);
            filesToDelete.AddRange(FormatPaths(entry.Id));
            if (_original.Id == entry.Id) _original = default;
        }
        if (ids.Count > 0) Data.Clips.RemoveAll(clip => ids.Contains(clip.Id));
        if (filesToDelete.Count > 0) QueueFileIo(() => DeleteFiles(filesToDelete));
        if (raise) Changed?.Invoke();
        QueueSave();
    }

    public void AddFiles(IEnumerable<string> paths, Guid? category)
    {
        var added = Shelf.AddFiles(Data, paths, category, DateTimeOffset.Now);
        foreach (var file in added) ShelfRules.Apply(Data, file);
        Edited();
    }
    public void RemoveFiles(IEnumerable<TransferFile> files)
    {
        var ids = files.Select(file => file.Id).ToHashSet();
        if (ids.Count > 0) Data.Files.RemoveAll(file => ids.Contains(file.Id));
        Edited();
    }

    // ---- Pictures ----
    // The thumbnails read so far, each with the width it was decoded at and an LRU tick: a wider one is read when a wider one is asked for.
    private readonly Dictionary<Guid, (BitmapSource? Image, int Width, long Tick)> _thumbs = [];
    private readonly Dictionary<Guid, (int Width, List<Action<BitmapSource?>> Waiting)> _decoding = [];
    private readonly ConcurrentDictionary<Guid, byte[]> _pendingPictures = new();
    private readonly ConcurrentDictionary<Guid, ClipFormats> _pendingRich = new();
    private readonly object _fileIoGate = new();
    private Task _fileIo = Task.CompletedTask;
    private long _thumbClock;
    private int _thumbGen;
    private static int _reading;
    // Thumbnails being decoded; for the pictures of the README, which wait for them.
    public static int Reading => Volatile.Read(ref _reading);
    private string PicturePath(Guid id) => Path.Combine(_pictures, id.ToString("N") + ".dat");
    private void QueueFileIo(Action work)
    {
        lock (_fileIoGate)
        {
            _fileIo = _fileIo.ContinueWith(_ => work(), TaskScheduler.Default);
        }
    }
    private static void DeleteFiles(List<string> paths)
    {
        foreach (var path in paths)
            try { File.Delete(path); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
    private bool WritePicture(Guid id, byte[] png)
    {
        if (_unreadable) return false;
        _pendingPictures[id] = png;
        QueueFileIo(() =>
        {
            try
            {
                Directory.CreateDirectory(_pictures);
                File.WriteAllBytes(PicturePath(id), png);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            finally { _pendingPictures.TryRemove(new KeyValuePair<Guid, byte[]>(id, png)); }
        });
        return true;
    }
    public byte[]? PictureBytes(Guid id)
    {
        if (_pendingPictures.TryGetValue(id, out var pending)) return pending;
        try
        {
            var path = PicturePath(id);
            if (!File.Exists(path)) return null;
            var bytes = File.ReadAllBytes(path);
            // A PNG starts with its signature; a picture saved encrypted by an earlier version does not.
            return bytes.AsSpan().StartsWith(PngSignature) ? bytes : ProtectedData.Unprotect(bytes, null, DataProtectionScope.CurrentUser);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException) { return null; }
    }
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    // The picture decoded at most this many pixels wide; the row's thumbnails are kept, the details' full picture is not.
    public BitmapSource? Picture(Guid id, int decodeWidth = 0)
    {
        if (decodeWidth > 0 && _thumbs.TryGetValue(id, out var known) && known.Width >= decodeWidth)
        {
            _thumbs[id] = (known.Image, known.Width, ++_thumbClock);
            return known.Image;
        }
        var image = Decode(id, decodeWidth);
        if (decodeWidth > 0) Keep(id, image, decodeWidth);
        return image;
    }
    public BitmapSource? CachedThumb(Guid id)
    {
        if (!_thumbs.TryGetValue(id, out var known)) return null;
        _thumbs[id] = (known.Image, known.Width, ++_thumbClock);
        return known.Image;
    }

    // Only one full-size detail needs decoding at a time. A quick step through
    // the entries cancels queued reads before they allocate another full image.
    private readonly SemaphoreSlim _detailReader = new(1, 1);
    public async Task<BitmapSource?> ReadDetailPicture(Guid id, CancellationToken cancel)
    {
        await _detailReader.WaitAsync(cancel).ConfigureAwait(false);
        Interlocked.Increment(ref _reading);
        try { return await Task.Run(() => Decode(id, 0), cancel).ConfigureAwait(false); }
        finally { Interlocked.Decrement(ref _reading); _detailReader.Release(); }
    }
    private void Keep(Guid id, BitmapSource? image, int width)
    {
        _thumbs[id] = (image, width, ++_thumbClock);
        if (_thumbs.Count > 300) TrimCache(240);
    }
    internal void TrimCache(int maxThumbs)
    {
        int limit = Math.Max(0, maxThumbs);
        if (_thumbs.Count <= limit) return;
        if (limit == 0) { _thumbs.Clear(); return; }
        var victims = _thumbs.OrderBy(p => p.Value.Tick).Take(_thumbs.Count - limit).Select(p => p.Key).ToList();
        foreach (var key in victims) _thumbs.Remove(key);
    }
    // An entry's thumbnail for a list. A picture the size of a screenshot takes some 60 ms to decode (measured: 2560 x 1440,
    // whatever the width asked), which held up the list each time such an entry scrolled into view. So it is decoded on a pool
    // thread: this gives the thumbnail when it has been read at that width or wider, else the narrower one read before, or
    // nothing, and `arrived` is called on this thread with the new one when it is there (null when the picture cannot be read).
    public BitmapSource? Thumb(Guid id, int width, Action<BitmapSource?> arrived)
    {
        if (_thumbs.TryGetValue(id, out var known))
        {
            _thumbs[id] = (known.Image, known.Width, ++_thumbClock);
            if (known.Width >= width) return known.Image;
        }
        if (_decoding.TryGetValue(id, out var under) && under.Width >= width) { under.Waiting.Add(arrived); return known.Image; }
        var waiting = new List<Action<BitmapSource?>> { arrived };
        _decoding[id] = (width, waiting);
        var dispatcher = Dispatcher.CurrentDispatcher;
        int gen = Volatile.Read(ref _thumbGen);
        Interlocked.Increment(ref _reading);
        Task.Run(() =>
        {
            var image = gen == Volatile.Read(ref _thumbGen) ? Decode(id, width) : null;
            dispatcher.BeginInvoke(() =>
            {
                Interlocked.Decrement(ref _reading);
                if (gen != Volatile.Read(ref _thumbGen)) return;
                if (_decoding.TryGetValue(id, out var now) && now.Waiting == waiting) _decoding.Remove(id);
                Keep(id, image, width);
                foreach (var each in waiting) each(image);
            });
        });
        return known.Image;
    }
    private BitmapSource? Decode(Guid id, int decodeWidth)
    {
        try
        {
            if (_pendingPictures.TryGetValue(id, out var pending))
            {
                using var mem = new MemoryStream(pending, writable: false);
                return DecodeStream(mem, decodeWidth);
            }
            string path = PicturePath(id);
            if (!File.Exists(path)) return null;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> header = stackalloc byte[8];
            int read = stream.Read(header);
            stream.Position = 0;
            if (read == 8 && header.SequenceEqual(PngSignature))
                return DecodeStream(stream, decodeWidth);
            var raw = new byte[stream.Length];
            stream.ReadExactly(raw);
            var plain = ProtectedData.Unprotect(raw, null, DataProtectionScope.CurrentUser);
            using var decoded = new MemoryStream(plain, writable: false);
            return DecodeStream(decoded, decodeWidth);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException or NotSupportedException or ArgumentException or InvalidOperationException or FileFormatException)
        { return null; }
    }
    private static BitmapSource DecodeStream(Stream stream, int decodeWidth)
    {
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = stream;
        if (decodeWidth > 0) bitmap.DecodePixelWidth = decodeWidth;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    // ---- Rich forms ----
    private string RichPath(Guid id, string format) => Path.Combine(_pictures, id.ToString("N") + "." + format);
    private List<string> FormatPaths(Guid id) => [RichPath(id, "formats"), RichPath(id, "html"), RichPath(id, "rtf")];

    private void WriteRich(Guid id, ClipFormats formats)
    {
        if (_unreadable) return;
        _pendingRich[id] = formats;
        QueueFileIo(() =>
        {
            try
            {
                DeleteFiles(FormatPaths(id));
                if (formats.Empty) return;
                Directory.CreateDirectory(_pictures);
                using var file = File.Create(RichPath(id, "formats"));
                formats.Write(file);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            finally { _pendingRich.TryRemove(new KeyValuePair<Guid, ClipFormats>(id, formats)); }
        });
    }

    private void ApplyRich(Guid id, DataObject data)
    {
        if (_pendingRich.TryGetValue(id, out var pending)) { pending.Apply(data); return; }
        try
        {
            var path = RichPath(id, "formats");
            if (File.Exists(path))
            {
                using var stream = File.OpenRead(path);
                ClipFormats.Read(stream).Apply(data);
                return;
            }
            // Earlier versions stored UTF-8 text in two sidecars.
            foreach (var (suffix, format) in new[] { ("html", DataFormats.Html), ("rtf", DataFormats.Rtf) })
            {
                path = RichPath(id, suffix);
                if (File.Exists(path) && File.ReadAllText(path) is { Length: > 0 } text) data.SetData(format, text);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    public void DropRich(Guid id)
    {
        if (_original.Id == id) _original = default;
        WriteRich(id, new ClipFormats());
    }

    // The page is switched off: the thumbnails and the files' icons it showed are let go (App.ReleaseUnused); the entries stay, as
    // they are what is saved. False when there was nothing to let go.
    public bool Rest()
    {
        Interlocked.Increment(ref _thumbGen);
        _decoding.Clear();
        bool held = _thumbs.Count > 0 | ShelfFiles.Rest();
        _thumbs.Clear();
        return held;
    }

    // ---- Saving ----
    private void Load()
    {
        if (_apart && !Directory.Exists(_folder))
        {
            Offline = true; Data = new(); _lookForFolder.Start();
            return;
        }
        try
        {
            byte[] bytes;
            try { bytes = File.ReadAllBytes(_file); }
            catch (FileNotFoundException) { return; }
            catch (DirectoryNotFoundException) when (!_apart) { return; }
            // The JSON starts with "{"; a list saved encrypted by an earlier version does not.
            Data = ShelfData.Deserialize(bytes is [(byte)'{', ..] ? bytes : ProtectedData.Unprotect(bytes, null, DataProtectionScope.CurrentUser));
            // A history saved with the rich forms in it: they move to their own files, and the list is saved without them.
            if (Shelf.TakeRich(Data) is { Count: > 0 } rich)
            {
                foreach (var (clip, html, rtf) in rich) WriteRich(clip.Id, ClipFormats.FromText(html, rtf));
                QueueSave();
            }
            RemoveStrays();
        }
        // A file that cannot be read (another user's, damaged) is left as it is and nothing is written over it.
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException or System.Text.Json.JsonException)
        { _unreadable = true; Data = new(); }
    }
    // A picture or rich form is written as it is copied, the list only a moment later; files whose entry is not in the list (BrimDeck
    // ended in between) are deleted when it starts.
    private void RemoveStrays()
    {
        try
        {
            if (!Directory.Exists(_pictures)) return;
            var ids = Data.Clips.Select(clip => clip.Id).ToHashSet();
            foreach (var file in Directory.EnumerateFiles(_pictures).ToList())
                if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out var id) && !ids.Contains(id))
                    try { File.Delete(file); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
    public void QueueSave() { _save.Stop(); _save.Start(); }

    private void LookForFolder()
    {
        bool there;
        try { there = Directory.Exists(_folder); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { there = false; }
        if (!there) return;
        _lookForFolder.Stop();
        Offline = false;
        Load();
        if (_applied && _settings().ClipboardKeepHistory) Expire(raise: false);
        OfflineChanged?.Invoke();
        Changed?.Invoke();
    }
    // A shallow snapshot is taken here, on the thread that changes the lists, so what is written is whole; streaming JSON
    // serialization and file I/O run on a worker thread, one write after another, avoiding LOH byte[] buffers on the UI thread.
    // wait: written before this returns (leaving BrimDeck).
    internal Func<bool>? CanTrimAfterSave { get; set; }
    private Task _writing = Task.CompletedTask;
    public void Save(bool wait = false)
    {
        _save.Stop();
        if (_unreadable || Offline) return;
        var snapshot = Data.SnapshotForSave();
        bool trimAfter = !wait && HeapPages.Out && CanTrimAfterSave?.Invoke() == true;
        _writing = _writing.ContinueWith(_ => Write(snapshot, trimAfter), TaskScheduler.Default);
        if (wait)
        {
            Task fileIo;
            lock (_fileIoGate) fileIo = _fileIo;
            Task.WaitAll(fileIo, _writing);
        }
    }
    private void Write(ShelfData snapshot, bool trimAfter)
    {
        try
        {
            Directory.CreateDirectory(_folder);
            var temp = _file + ".tmp";
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 16384))
                snapshot.SerializeTo(stream);
            File.Move(temp, _file, true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        // Re-unlock heap pages touched while serializing history if panels are still collapsed and no pointer approached.
        if (trimAfter && HeapPages.Out) HeapPages.Trim();
    }
    // Leaving BrimDeck: the history goes, unless it is kept past an exit (then only what has grown too old); what is kept
    // (ShelfData.Kept) stays. The pictures written for dragging go too.
    public void Exit()
    {
        _expire.Stop();
        if (_settings().ClipboardKeepHistory) Expire(raise: false);
        else Remove(Shelf.History(Data), raise: false);
        Save(wait: true);
        try { if (Directory.Exists(DragFolder)) Directory.Delete(DragFolder, true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    // ---- Dragging a picture out ----
    // Browsers and Electron applications (Claude, chat clients) take a dropped picture only as a file, not as picture data, so a
    // picture dragged out is also written, unencrypted, to a file of its own under the temporary folder. Files older than ten
    // minutes are cleared at each drag and the folder at exit.
    private static string DragFolder => Path.Combine(Path.GetTempPath(), "BrimDeck", "Drag");
    public string? PictureFile(ClipEntry entry)
    {
        if (entry.Kind != ClipKind.Image || PictureBytes(entry.Id) is not { } png) return null;
        try
        {
            Directory.CreateDirectory(DragFolder);
            foreach (var old in Directory.EnumerateFiles(DragFolder).Where(file => DateTime.UtcNow - File.GetLastWriteTimeUtc(file) > TimeSpan.FromMinutes(10)).ToList())
                try { File.Delete(old); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            string path = Path.Combine(DragFolder, Loc.T("图片 ", "Picture ") + entry.Copied.ToLocalTime().ToString("yyyy-MM-dd HHmmss", System.Globalization.CultureInfo.InvariantCulture) + ".png");
            File.WriteAllBytes(path, png);
            return path;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    // ---- Putting on the clipboard ----
    public DataObject ClipData(ClipEntry entry, bool plain = false)
    {
        var data = new DataObject();
        if (!plain) ApplyRich(entry.Id, data);
        if (entry.Kind == ClipKind.Image)
        {
            if (PictureBytes(entry.Id) is { } png)
            {
                var image = BitmapFrame.Create(new MemoryStream(png), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                return ImageData(png, image, data);
            }
        }
        else data.SetText(entry.Text, TextDataFormat.UnicodeText);
        return data;
    }
    // A picture for the clipboard in two forms: PNG, for the applications that keep transparency, and a device-independent
    // bitmap, which every application reads (Windows makes the other bitmap forms from it). The bitmap WPF's own SetImage
    // puts there could not be read back by other WPF and Windows Forms programs.
    internal static DataObject ImageData(byte[] png, BitmapSource image, DataObject? data = null)
    {
        data ??= new DataObject();
        data.SetData(DataFormats.Dib, new MemoryStream(Dib(image)), false);
        data.SetData("PNG", new MemoryStream(png, writable: false), false);
        return data;
    }
    // BITMAPINFOHEADER and 32-bit pixels, the rows from the bottom up.
    private static byte[] Dib(BitmapSource image)
    {
        var source = image.Format == System.Windows.Media.PixelFormats.Bgra32 ? image : new FormatConvertedBitmap(image, System.Windows.Media.PixelFormats.Bgra32, null, 0);
        int width = source.PixelWidth, height = source.PixelHeight, stride = width * 4;
        var dib = new byte[40 + stride * height];
        BitConverter.TryWriteBytes(dib.AsSpan(0), 40);
        BitConverter.TryWriteBytes(dib.AsSpan(4), width);
        BitConverter.TryWriteBytes(dib.AsSpan(8), height);
        BitConverter.TryWriteBytes(dib.AsSpan(12), (short)1);
        BitConverter.TryWriteBytes(dib.AsSpan(14), (short)32);
        BitConverter.TryWriteBytes(dib.AsSpan(20), stride * height);
        source.CopyPixels(new Int32Rect(0, 0, width, height), dib, stride, 40);
        var temp = new byte[stride];
        for (int top = 0, bottom = height - 1; top < bottom; top++, bottom--)
        {
            int topOff = 40 + top * stride, bottomOff = 40 + bottom * stride;
            Buffer.BlockCopy(dib, topOff, temp, 0, stride);
            Buffer.BlockCopy(dib, bottomOff, dib, topOff, stride);
            Buffer.BlockCopy(temp, 0, dib, bottomOff, stride);
        }
        return dib;
    }
    public static DataObject TextData(string text) { var data = new DataObject(); data.SetText(text, TextDataFormat.UnicodeText); return data; }
    // Files to paste or drop. Preferred DropEffect tells the Explorer to copy them (1), or, for a drag set to move, to move them (2)
    // even to another drive.
    public static DataObject FileData(IEnumerable<string> paths, bool move = false)
    {
        var list = new StringCollection(); list.AddRange(paths.ToArray());
        var data = new DataObject(); data.SetFileDropList(list);
        data.SetData("Preferred DropEffect", new MemoryStream(BitConverter.GetBytes(move ? 2 : 1)));
        return data;
    }

    // Puts data on the clipboard, without recording it as a new copy. The clipboard may be held by another application for a moment:
    // SetDataObject waits for it itself, for about a second, on this thread. Asking again would hold the panel that long once more.
    public bool Put(DataObject data)
    {
        try
        {
            Clipboard.SetDataObject(data, true);
            _watch?.IgnoreCurrent();
            return true;
        }
        catch (ExternalException) { return false; }
    }

    // While the source still owns this exact copy, leave its data object intact, including delayed
    // formats that only the source can supply. Never infer identity from equal text or list position.
    internal bool IsOriginal(ClipEntry entry, uint sequence) =>
        sequence != 0 && _original == (entry.Id, sequence);

    public bool Copy(ClipEntry entry, bool plain = false) =>
        (!plain && IsOriginal(entry, ClipboardWatch.GetClipboardSequenceNumber())) || Put(ClipData(entry, plain));

    public void Paste(ClipEntry entry, bool plain, Action<PasteResult> done)
    {
        if (!Copy(entry, plain)) { done(PasteResult.Busy); return; }
        PasteCurrent(done);
    }

    // The window to paste into after the panel took the focus for typing (MainWindow.ShelfTyping).
    public IntPtr TypingTarget { get; set; }

    // Puts data on the clipboard and pastes it into the window the user was typing in. done: Pasted once Ctrl+V was sent; Copied
    // when it could only be copied (no other window to paste into, or keys still held after a second); Busy when another program
    // held the clipboard and nothing was put there.
    //
    // The paste is always tried first. A window of a program run as administrator does not take it: Windows drops the keys an
    // ordinary program sends there, and says nothing of it, SendInput reporting them sent all the same. So once the paste has
    // been tried, whether it seemed to go or not, the window's program is looked at: with more rights than BrimDeck it cannot
    // have had the paste. Such a window is pasted into by the paste helper instead (PasteHelper), once it is in front; done is
    // Elevated only when the helper could not do it (the UAC prompt declined).
    public void Paste(DataObject data, Action<PasteResult> done)
    {
        if (!Put(data)) { done(PasteResult.Busy); return; }
        PasteCurrent(done);
    }

    private void PasteCurrent(Action<PasteResult> done)
    {
        uint sequence = ClipboardWatch.GetClipboardSequenceNumber();
        var target = PasteInput.IsOther(PasteInput.Foreground) ? PasteInput.Foreground : TypingTarget;
        // A click on a capturable panel can leave no window, or the panel itself, in front (WindowsHost.ForegroundForRules): the paste
        // goes to the window that was in front before.
        if (!PasteInput.IsOther(target)) target = WindowsHost.LastForeground;
        if (!PasteInput.IsOther(target)) { done(PasteResult.Copied); return; }
        bool helped = PasteInput.HasMoreRights(target);
        void Tried(bool sent) => done(helped ? PasteResult.Elevated : sent ? PasteResult.Pasted : PasteResult.Copied);
        long started = Environment.TickCount64;
        bool asked = false;
        var wait = new DispatcherTimer(DispatcherPriority.Input, _dispatcher) { Interval = TimeSpan.FromMilliseconds(20) };
        wait.Tick += (_, _) =>
        {
            bool late = Environment.TickCount64 - started > 1000;
            if (PasteInput.Foreground != target)
            {
                if (!asked) { asked = true; PasteInput.Activate(target); }
                if (late) { wait.Stop(); Tried(false); }
                return;
            }
            if (PasteInput.ModifiersDown) { if (late) { wait.Stop(); Tried(false); } return; }
            wait.Stop();
            // Never paste another application's newer copy while waiting for focus.
            if (sequence != ClipboardWatch.GetClipboardSequenceNumber()) { done(PasteResult.Busy); return; }
            if (helped) PasteThroughHelper(target, done);
            else Tried(PasteInput.SendPaste());
        };
        wait.Start();
    }

    // An emoji or symbol of the clipboard page's "表情" and "符号": typed into the window being typed in as characters
    // (PasteInput.SendText), so what the user copied stays on the clipboard and nothing new is recorded; a window run as
    // administrator gets it from the paste helper. With no window to type into it is put on the clipboard (Copied), unrecorded.
    public void Type(string text, Action<PasteResult> done)
    {
        var target = PasteInput.IsOther(PasteInput.Foreground) ? PasteInput.Foreground : TypingTarget;
        if (!PasteInput.IsOther(target)) target = WindowsHost.LastForeground;
        if (!PasteInput.IsOther(target)) { done(Put(TextData(text)) ? PasteResult.Copied : PasteResult.Busy); return; }
        bool helped = PasteInput.HasMoreRights(target);
        long started = Environment.TickCount64;
        bool asked = false;
        var wait = new DispatcherTimer(DispatcherPriority.Input, _dispatcher) { Interval = TimeSpan.FromMilliseconds(20) };
        void Copy() => done(Put(TextData(text)) ? PasteResult.Copied : PasteResult.Busy);
        wait.Tick += (_, _) =>
        {
            bool late = Environment.TickCount64 - started > 1000;
            if (PasteInput.Foreground != target)
            {
                if (!asked) { asked = true; PasteInput.Activate(target); }
                if (late) { wait.Stop(); Copy(); }
                return;
            }
            if (PasteInput.ModifiersDown) { if (late) { wait.Stop(); Copy(); } return; }
            wait.Stop();
            if (helped) TypeThroughHelper(target, text, done);
            else if (PasteInput.SendText(text)) done(PasteResult.Pasted);
            else Copy();
        };
        wait.Start();
    }

    private PasteHelper? _pasteHelper;
    private async void PasteThroughHelper(IntPtr target, Action<PasteResult> done)
    {
        _pasteHelper ??= new PasteHelper();
        bool pasted = await _pasteHelper.PasteAsync(target);
        _ = _dispatcher.BeginInvoke(() => done(pasted ? PasteResult.Pasted : PasteResult.Elevated));
    }
    private async void TypeThroughHelper(IntPtr target, string text, Action<PasteResult> done)
    {
        _pasteHelper ??= new PasteHelper();
        bool typed = await _pasteHelper.TypeAsync(target, text);
        _ = _dispatcher.BeginInvoke(() =>
        {
            if (typed) { done(PasteResult.Pasted); return; }
            done(Put(TextData(text)) ? PasteResult.Elevated : PasteResult.Busy);
        });
    }

    public void Dispose() { _expire.Stop(); _lookForFolder.Stop(); _watch?.Dispose(); _watch = null; _pasteHelper?.Dispose(); _pasteHelper = null; }
}
