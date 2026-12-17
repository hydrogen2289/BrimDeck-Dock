using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BrimDeck.Core;

// Soda Music's own lyrics. Windows reports Soda Music's song by its title, artists and length only, and much of Soda Music's
// catalog is found on no other lyric service (measured: of six songs it played in a row, three had no lyrics elsewhere). Soda
// Music keeps its play queues, with each song's ID, title, artists and length, in a file of its own (LunaStorage\QueueCache:
// "LUNA" and gzipped JSON), and the song's share data (seo_track, which needs no sign-in) gives its word-timed lyrics by that ID.
public sealed partial class LyricsService
{
    public const string SodaSource = "汽水音乐";
    // How long to wait for Soda Music to save a queue that holds the song (a song played from a new list); the other lyric services
    // are asked meanwhile (FindAll).
    private static readonly TimeSpan SodaWait = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan SodaPoll = TimeSpan.FromMilliseconds(300);
    // The queue file is some kilobytes, its JSON a few hundred; a larger one is not read.
    private const int MaxSodaQueueBytes = 16 * 1024 * 1024;
    private readonly Func<string?> _sodaQueueFile;

    private static string SodaQueueFile() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SodaMusic", "LunaStorage", "QueueCache");

    internal sealed record SodaEntry(string Id, string Title, string Artist, double Seconds);

    private async Task<Lyrics> FindSoda(MediaTrack track, CancellationToken token) =>
        await FindSodaTrackId(track, token) is { Length: > 0 } id ? await FindSodaId(id, track.Duration.TotalSeconds, token) : Lyrics.Empty;

    // The song's Soda Music ID from Soda Music's queues, "" when none of them holds it.
    private async Task<string> FindSodaTrackId(MediaTrack track, CancellationToken token)
    {
        var deadline = DateTime.UtcNow + SodaWait;
        DateTime written = default;
        while (true)
        {
            if (_sodaQueueFile() is { Length: > 0 } path && new FileInfo(path) is { Exists: true } file && file.LastWriteTimeUtc != written)
            {
                written = file.LastWriteTimeUtc;
                if (SodaTrackId(track, ReadSodaQueue(path)) is { Length: > 0 } id) return id;
            }
            if (DateTime.UtcNow >= deadline) return "";
            await Task.Delay(SodaPoll, token);
        }
    }

    // The entry that fits the song best (FitOf); the queues' last played songs come first, so a song in several queues is the one
    // just played.
    internal static string SodaTrackId(MediaTrack track, IReadOnlyList<SodaEntry> entries) =>
        Fitting(track, entries, entry => (entry.Title, entry.Artist, entry.Seconds)).FirstOrDefault()?.Id ?? "";

    // Every song of every queue in the file, each queue's last played song first; none when the file cannot be read.
    internal static IReadOnlyList<SodaEntry> ReadSodaQueue(string path)
    {
        byte[] json;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> magic = stackalloc byte[4];
            if (stream.ReadAtLeast(magic, 4, throwOnEndOfStream: false) != 4 || !magic.SequenceEqual("LUNA"u8)) return [];
            using var gzip = new GZipStream(stream, CompressionMode.Decompress);
            using var buffer = new MemoryStream();
            var chunk = new byte[65536];
            int read;
            while ((read = gzip.Read(chunk)) > 0)
            {
                if (buffer.Length + read > MaxSodaQueueBytes) return [];
                buffer.Write(chunk, 0, read);
            }
            json = buffer.ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { return []; }
        try { return SodaEntries(json); }
        catch (JsonException) { return []; }
    }

    internal static IReadOnlyList<SodaEntry> SodaEntries(ReadOnlySpan<byte> json)
    {
        var reader = new Utf8JsonReader(json);
        using var document = JsonDocument.ParseValue(ref reader);
        if (document.RootElement.ValueKind != JsonValueKind.Object) return [];
        var last = new List<SodaEntry>();
        var rest = new List<SodaEntry>();
        foreach (var queue in document.RootElement.EnumerateObject())
        {
            if (queue.Value.ValueKind != JsonValueKind.Object || !queue.Value.TryGetProperty("playables", out var playables) || playables.ValueKind != JsonValueKind.Array) continue;
            string lastKey = Str(queue.Value, "lastPlayedKey");
            foreach (var playable in playables.EnumerateArray())
            {
                if (playable.ValueKind != JsonValueKind.Object || !playable.TryGetProperty("track", out var song) || song.ValueKind != JsonValueKind.Object) continue;
                string id = Str(song, "id");
                if (!SodaIdRegex().IsMatch(id)) continue;
                string artist = song.TryGetProperty("artists", out var artists) && artists.ValueKind == JsonValueKind.Array
                    ? string.Join(" / ", artists.EnumerateArray().Where(a => a.ValueKind == JsonValueKind.Object).Select(a => Str(a, "name")).Where(name => name.Length > 0))
                    : "";
                var entry = new SodaEntry(id, Str(song, "name"), artist, Num(song, "duration") / 1000);
                (lastKey.Length > 0 && Str(playable, "key") == lastKey ? last : rest).Add(entry);
            }
        }
        return [.. last, .. rest];
    }

    private async Task<Lyrics> FindSodaId(string id, double duration, CancellationToken token)
    {
        if (!SodaIdRegex().IsMatch(id)) return Lyrics.Empty;
        var data = await Get("https://api.qishui.com/luna/h5/seo_track?track_id=" + id, token);
        if (data is not { ValueKind: JsonValueKind.Object } root || !root.TryGetProperty("lyric", out var lyric) || lyric.ValueKind != JsonValueKind.Object) return Lyrics.Empty;
        string content = Str(lyric, "content");
        if (content.Length == 0) return Lyrics.Empty;
        return Str(lyric, "type") == "krc" ? ParseSodaKrc(content, duration) : Lyrics.Parse(content, content, duration, SodaSource);
    }

    // Soda Music's word-timed lyric opens a line with its start and length in milliseconds, then each word with the time it is
    // sung after the line's start, how long it is sung and a fixed third field: [1266,3439]<0,267,0>You <280,254,0>keep. That is
    // NetEase's yrc with each word's time counted from the line's start, so the words are put on the song's clock and read as yrc.
    internal static Lyrics ParseSodaKrc(string krc, double duration)
    {
        var yrc = new StringBuilder(krc.Length + krc.Length / 4);
        foreach (var row in krc.Split('\n'))
        {
            var head = SodaLineRegex().Match(row);
            if (!head.Success) { yrc.Append(row).Append('\n'); continue; }
            long start = long.Parse(head.Groups[1].Value);
            yrc.Append(row, 0, head.Length);
            yrc.Append(SodaWordRegex().Replace(row[head.Length..], word =>
                $"({start + long.Parse(word.Groups[1].Value)},{word.Groups[2].Value},{word.Groups[3].Value})"));
            yrc.Append('\n');
        }
        return Lyrics.ParseYrc(yrc.ToString(), duration, SodaSource);
    }

    // Soda Music's IDs are 19 digits (measured), longer than the other services' (NumericIdRegex).
    [GeneratedRegex(@"\A[0-9]{1,20}\z")] private static partial Regex SodaIdRegex();
    [GeneratedRegex(@"\A\s*\[(\d{1,9}),\d{1,9}\]")] private static partial Regex SodaLineRegex();
    [GeneratedRegex(@"<(\d{1,9}),(\d{1,9}),(-?\d{1,9})>")] private static partial Regex SodaWordRegex();
}
