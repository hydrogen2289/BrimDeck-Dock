using System.Security.Cryptography;
using System.Text;

namespace BrimDeck.Core.ClipboardSync;

// What was copied on this computer in the last two minutes, while an input method's sync runs: a copy that its service then
// hands back, through that input method's own client on this computer, is the user's own copy and not one from another
// device. Not what was received from another device, nor what an input method's client wrote. A picture is kept as its PNG
// and compared only when one of the same size comes back. Safe to use from any thread.
public sealed class LocalCopies(Func<DateTime>? clock = null)
{
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(2);
    private const int MaxEntries = 16, MaxPictures = 4;
    private readonly Func<DateTime> _clock = clock ?? (() => DateTime.UtcNow);
    private readonly LinkedList<Entry> _entries = new();
    private readonly object _gate = new();

    private sealed class Entry(DateTime time, object key)
    {
        public DateTime Time { get; } = time;
        public object Key { get; } = key;
        public string? Text { get; init; }
        public byte[]? Png { get; init; }
        public int Width { get; init; }
        public int Height { get; init; }
        public Guid? HistoryId { get; set; }
    }

    public void RememberText(string text, object key) => Add(new Entry(_clock(), key) { Text = Hash(text) });
    public void RememberPicture(byte[] png, int width, int height, object key) => Add(new Entry(_clock(), key) { Png = png, Width = width, Height = height });

    // The history entry this copy became, to bring it back to the top when the same comes back.
    public void Link(object key, Guid historyId)
    {
        lock (_gate) foreach (var entry in _entries) if (ReferenceEquals(entry.Key, key)) entry.HistoryId = historyId;
    }

    public void Clear() { lock (_gate) _entries.Clear(); }

    public bool FindText(string text, out Guid? historyId)
    {
        string hash = Hash(text);
        lock (_gate)
        {
            Expire();
            foreach (var entry in _entries)
                if (entry.Text == hash) { historyId = entry.HistoryId; return true; }
        }
        historyId = null; return false;
    }

    // Whether a picture of this size was copied here: only then is one that came back decoded and compared.
    public bool HasPicture(int width, int height)
    {
        lock (_gate) { Expire(); return _entries.Any(entry => entry.Png is not null && entry.Width == width && entry.Height == height); }
    }

    // same: whether a PNG copied here has the very pixels of the picture that came back. Asked only of pictures of its size,
    // newest first, outside the lock.
    public bool FindPicture(int width, int height, Func<byte[], bool> same, out Guid? historyId)
    {
        List<Entry> candidates;
        lock (_gate) { Expire(); candidates = [.. _entries.Where(entry => entry.Png is not null && entry.Width == width && entry.Height == height)]; }
        foreach (var entry in candidates)
            if (same(entry.Png!)) { historyId = entry.HistoryId; return true; }
        historyId = null; return false;
    }

    private void Add(Entry entry)
    {
        lock (_gate)
        {
            Expire();
            _entries.AddFirst(entry);
            while (_entries.Count > MaxEntries) _entries.RemoveLast();
            int pictures = 0;
            for (var node = _entries.First; node is not null;)
            {
                var next = node.Next;
                if (node.Value.Png is not null && ++pictures > MaxPictures) _entries.Remove(node);
                node = next;
            }
        }
    }
    private void Expire()
    {
        var oldest = _clock() - Window;
        while (_entries.Last is { } last && last.Value.Time < oldest) _entries.RemoveLast();
    }
    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
