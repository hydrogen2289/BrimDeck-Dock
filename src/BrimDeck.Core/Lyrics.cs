using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BrimDeck.Core;

// A word of a timed line (Karaoke): the second it is sung, how many characters of the line it covers, and how long it is
// sung (0 where the lyric does not say: the word then lasts until the next one). The words keep the order they are sung,
// so each lights up as its time passes.
public sealed record LyricWord(double Time, int Count, double Duration = 0);
// How far a word-timed line is sung at a time (Karaoke): the characters the words cover so far, how fast the sweep moves
// through them (characters a second), and the characters it covers when it comes to rest at the end of the word being sung,
// where it waits for the next. The rate and the rest let a lyric area carry the sweep on between a player's reports, which
// come four times a second (MusicMarquee), so a character lights up as it is sung rather than the line jumping word by word.
public readonly record struct LyricSweep(double Sung, double Rate, double Rest);
// Lines without per-word times carry no Words (null): they are shown whole, with no Karaoke highlighting.
public sealed record LyricLine(double Seconds, string Text, IReadOnlyList<LyricWord>? Words = null);
// The lines shown around the one being sung: Before ends with the line just sung, After starts with the next one.
public sealed record LyricWindow(IReadOnlyList<string> Before, string Current, IReadOnlyList<string> After)
{
    public static LyricWindow Empty { get; } = new([], "", []);
    public static LyricWindow Only(string current) => new([], current, []);
}
public sealed partial record Lyrics(IReadOnlyList<LyricLine> Lines, bool Synced, string Source, bool Instrumental = false)
{
    public static Lyrics Empty { get; } = new([], true, "");
    // Apple Music's lines are shown this many seconds before they are sung, so that a line can be read as it starts.
    public const double AppleLead = 0.2;
    // A pause between lines shorter than this many seconds keeps the line before it shown; a longer one is shown as "♪".
    public const double Gap = 5;
    public bool QqPreview { get; init; }
    // A QQ preview's position restarts at zero inside its clip, while the lyrics are timed to the whole song. The clip's start
    // shifts a zero-based position onto the full song's timeline; null when it is not known, and the reported line is all there is.
    public double? QqPreviewStart { get; init; }
    // No lyrics were found because no lyrics site could be reached: every request failed before any answer (no connection, a
    // name that does not resolve, or a timeout). The page then says the PC is offline rather than that the song has none.
    public bool Offline { get; init; }
    public bool CanSynchronize(MediaTrack track) => Synced && track.HasTimeline;
    public (string Previous, string Current, string Next) At(MediaTrack track, DateTimeOffset now, LyricHold? hold = null)
    {
        if (!CanSynchronize(track)) return ("", "", "");
        if (!QqPreview || !track.IsQqMusic) return At(track.Position(now).TotalSeconds + (track.IsAppleMusic ? AppleLead : 0), hold);
        return Nearest(Around(track, now, 1, 1, hold));
    }
    public (string Previous, string Current, string Next) At(double seconds, LyricHold? hold = null)
    {
        if (Lines.Count == 0) return ("", Instrumental ? "♪" : "", "");
        if (!Synced) return ("", "", "");
        int index = FindIndex(seconds, hold);
        if (index < 0) return ("", "♪", Lines[0].Text);
        string text = string.IsNullOrWhiteSpace(Lines[index].Text) ? "♪" : Lines[index].Text;
        return (index > 0 ? Lines[index - 1].Text : "", text, index + 1 < Lines.Count ? Lines[index + 1].Text : "");
    }
    // The line that follows the one on show, and in how many seconds it starts: a surface that follows its line's length does
    // not narrow for a line that a longer one replaces a moment later (MainWindow.LyricRoomWidth). None where the lines are
    // not timed against the position, and after the last line.
    public (string Text, double In)? Following(MediaTrack track, DateTimeOffset now, LyricHold? hold = null)
    {
        if (!CanSynchronize(track) || QqPreview && track.IsQqMusic) return null;
        return Following(track.Position(now).TotalSeconds + (track.IsAppleMusic ? AppleLead : 0), hold);
    }
    public (string Text, double In)? Following(double seconds, LyricHold? hold = null)
    {
        if (Lines.Count == 0 || !Synced) return null;
        int next = FindIndex(seconds, hold) + 1;
        if (next >= Lines.Count) return null;
        return (string.IsNullOrWhiteSpace(Lines[next].Text) ? "♪" : Lines[next].Text, Math.Max(0, Lines[next].Seconds - seconds));
    }
    private static (string Previous, string Current, string Next) Nearest(LyricWindow window)
        => (window.Before.Count > 0 ? window.Before[^1] : "", window.Current, window.After.Count > 0 ? window.After[0] : "");
    // The current line with up to before lines above it and after lines below it, in the order they are sung.
    // hold: keeps the line on show through a small step back of the position (LyricHold).
    public LyricWindow Around(MediaTrack track, DateTimeOffset now, int before, int after, LyricHold? hold = null)
        => Around(track, track.Position(now), before, after, hold);
    // position: where the song is, which the bar already shows a seek's target at while the player has not reported it.
    public LyricWindow Around(MediaTrack track, TimeSpan position, int before, int after, LyricHold? hold = null)
    {
        if (!CanSynchronize(track)) return LyricWindow.Empty;
        if (!QqPreview || !track.IsQqMusic) return Around(position.TotalSeconds + (track.IsAppleMusic ? AppleLead : 0), before, after, hold);
        // The clip's position counts from zero inside the clip while the lyrics are timed to the whole song: its start puts the
        // position in the song, so a seek's target reads its line before the player reports it, and a repeat reads the right one.
        return QqPreviewStart is { } start
            ? Around(position.TotalSeconds + start, before, after, hold)
            : ReportedQqLine(track, before, after);
    }
    // A preview whose clip start is unknown: QQ's current line matched against the whole song, its own timestamp settling a chorus
    // that repeats. Nothing here reads a position, so it also serves the line playing when the start cannot be known.
    private LyricWindow ReportedQqLine(MediaTrack track, int before, int after)
    {
        string text = track.CurrentLyric ?? "";
        string key = NormalizeLine(text);
        if (key.Length == 0) return LyricWindow.Only(text.Length > 0 ? text : track.CurrentLyric is null ? "" : "♪");
        var matches = Lines.Select((line, index) => (Line: line, Index: index))
            .Where(row => NormalizeLine(row.Line.Text) == key).ToArray();
        if (matches.Length == 1) return Around(matches[0].Line.Seconds, before, after);
        if (matches.Length > 1 && track.CurrentLyricStart is { } start)
        {
            var nearest = matches.OrderBy(row => Math.Abs(row.Line.Seconds - start.TotalSeconds)).First();
            if (Math.Abs(nearest.Line.Seconds - start.TotalSeconds) <= 2) return Around(nearest.Line.Seconds, before, after);
        }
        // An unmatched line or ambiguous repeated chorus still has QQ's single-line fallback.
        return LyricWindow.Only(text);
    }
    private static string NormalizeLine(string text) => string.Concat(text.Where(char.IsLetterOrDigit)).ToUpperInvariant();
    // The line a position falls in, shifted exactly as Around shifts it, so a pointer on the bar and the lyrics it looks at share
    // one frame. -1 when the position cannot be placed: a track that cannot be synchronized, or a clip whose start is unknown.
    public int IndexAt(MediaTrack track, double seconds)
    {
        if (!CanSynchronize(track)) return -1;
        double shift = 0;
        if (QqPreview && track.IsQqMusic)
        {
            if (QqPreviewStart is not { } start) return -1;
            shift = start;
        }
        else if (track.IsAppleMusic) shift = AppleLead;
        return FindIndex(seconds + shift, null);
    }
    public LyricWindow Around(double seconds, int before, int after, LyricHold? hold = null)
    {
        before = Math.Max(0, before); after = Math.Max(0, after);
        if (Lines.Count == 0) return LyricWindow.Only(Instrumental ? "♪" : "");
        if (!Synced) return LyricWindow.Empty;
        int index = FindIndex(seconds, hold);
        string[] Texts(int from, int count)
        {
            int take = Math.Min(count, Lines.Count - from);
            if (take <= 0) return [];
            var result = new string[take];
            for (int i = 0; i < take; i++) result[i] = Lines[from + i].Text;
            return result;
        }
        if (index < 0) return new([], "♪", Texts(0, after));
        // LRC timestamps start a line; they do not specify how long it is sung.
        // Only an explicit blank line marks a gap before the next timestamp (Parse keeps only those of Gap or longer).
        string text = string.IsNullOrWhiteSpace(Lines[index].Text) ? "♪" : Lines[index].Text;
        int first = Math.Max(0, index - before);
        return new(Texts(first, index - first), text, Texts(index + 1, after));
    }
    // The line the position falls in (-1 before the first). hold keeps the line on show through a small
    // step back of the position (LyricHold), as the line the position fell in when it stepped back.
    internal int FindIndex(double seconds, LyricHold? hold)
    {
        int lo = 0, hi = Lines.Count - 1, index = -1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (Lines[mid].Seconds <= seconds) { index = mid; lo = mid + 1; }
            else hi = mid - 1;
        }
        return hold is null ? index : hold.Index(this, index, seconds);
    }
    // The current line and how far it is sung, word by word (Karaoke): the words whose time has passed and the part of the
    // word being sung, so the marquee can sweep the highlight through a character as it is sung. The words are the current
    // line's own; a line without per-word times, or none yet (an instrumental, the start of a gap), returns no words: the
    // line is drawn whole. A paused song reports no rate: the sweep stays where the song does.
    public (IReadOnlyList<LyricWord>? Words, LyricSweep Sweep) Karaoke(MediaTrack track, DateTimeOffset now, LyricHold? hold = null, bool simulate = false)
        => Karaoke(track, track.Position(now), hold, simulate);
    // position: where the song is, which the bar already shows a seek's target at while the player has not reported it.
    public (IReadOnlyList<LyricWord>? Words, LyricSweep Sweep) Karaoke(MediaTrack track, TimeSpan position, LyricHold? hold = null, bool simulate = false)
    {
        if (!CanSynchronize(track)) return (null, default);
        // A preview's position counts from zero inside its clip while the words are timed to the whole song: its start places the
        // sweep. Without that start there is nowhere to place it.
        bool clip = QqPreview && track.IsQqMusic;
        double seconds;
        if (clip)
        {
            if (QqPreviewStart is not { } start) return (null, default);
            seconds = position.TotalSeconds + start;
        }
        else seconds = position.TotalSeconds + (track.IsAppleMusic ? AppleLead : 0);
        var (words, sweep) = Karaoke(seconds, hold, simulate, clip ? 0 : track.Duration.TotalSeconds);
        return (words, track.State == MediaState.Playing ? sweep : sweep with { Rate = 0 });
    }
    private readonly Dictionary<int, IReadOnlyList<LyricWord>> _simulatedWords = new();
    // The simulated sweep crosses a line at the song's singing pace, not over all the time until the next line: a line before an
    // interlude is sung through and the sweep then rests on its last character until the next line starts.
    private (IReadOnlyList<LyricWord>? Words, LyricSweep Sweep) SimulatedKaraoke(double seconds, double duration, LyricHold? hold)
    {
        int index = FindIndex(seconds, hold);
        if (index < 0 || Instrumental || string.IsNullOrWhiteSpace(Lines[index].Text)) return (null, default);
        var line = Lines[index];
        double end = index + 1 < Lines.Count ? Lines[index + 1].Seconds : duration > line.Seconds ? duration : line.Seconds + 4.8;
        double span = Math.Clamp(TrimmedLength(line.Text) * CharacterSeconds(), .75, Math.Max(.75, end - line.Seconds));
        double progress = Math.Clamp((seconds - line.Seconds) / span, 0, 1);
        // Words made for a line are kept, so the lyric area sees the same line from one frame to the next; a copy of these
        // lyrics with other lines (with) makes them again.
        if (!_simulatedWords.TryGetValue(index, out var words) || words[0].Time != line.Seconds || words[0].Count != line.Text.Length)
            _simulatedWords[index] = words = new[] { new LyricWord(line.Seconds, line.Text.Length) };
        return (words, new(line.Text.Length * progress, progress < 1 ? line.Text.Length / span : 0, line.Text.Length));
    }
    // The seconds one character takes to sing in this lyric: the median of each line's time until the next line shared among its
    // characters. Most lines run on into the next one, so the median is the song's pace; lines before an interlude are the few
    // that give much more. Kept for these lines.
    private (IReadOnlyList<LyricLine> Lines, double Seconds)? _characterSeconds;
    internal double CharacterSeconds()
    {
        if (_characterSeconds is { } known && ReferenceEquals(known.Lines, Lines)) return known.Seconds;
        var paces = new List<double>();
        for (int i = 0; i + 1 < Lines.Count; i++)
        {
            int length = TrimmedLength(Lines[i].Text);
            double gap = Lines[i + 1].Seconds - Lines[i].Seconds;
            if (length > 0 && gap > 0) paces.Add(gap / length);
        }
        paces.Sort();
        // The lower middle of an even count, so two lines with one interlude between them still give the singing pace.
        double seconds = paces.Count > 0 ? paces[(paces.Count - 1) / 2] : .35;
        _characterSeconds = (Lines, seconds);
        return seconds;
    }
    // A look at another time (the bar under the pointer) asks for the same sweep as playing does: a line without word times is
    // simulated at the song's pace when simulate is set, over the song's own duration.
    public (IReadOnlyList<LyricWord>? Words, LyricSweep Sweep) Karaoke(double seconds, LyricHold? hold = null, bool simulate = false, double duration = 0)
    {
        int index = FindIndex(seconds, hold);
        if (index < 0 || index >= Lines.Count) return (null, default);
        if (Lines[index].Words is { Count: > 0 } words) return (words, Swept(words, seconds));
        if (!simulate) return (null, default);
        return SimulatedKaraoke(seconds, duration > 0 ? duration : Lines[^1].Seconds + 4.8, hold);
    }
    // A word covers its characters over the time it is sung — its own duration where the lyric gives one (yrc), otherwise
    // until the next word — so the sweep crosses the word a character at a time instead of lighting it whole. Before the
    // first word, and between one word's end and the next one's start, it rests where it stands.
    private static LyricSweep Swept(IReadOnlyList<LyricWord> words, double seconds)
    {
        int sung = 0, index = 0;
        while (index < words.Count && words[index].Time <= seconds) sung += words[index++].Count;
        if (index == 0) return new(0, 0, 0);
        var word = words[index - 1];
        double end = word.Duration > 0 ? word.Time + word.Duration : index < words.Count ? words[index].Time : 0;
        if (end <= word.Time) return new(sung, 0, sung);
        double part = Math.Clamp((seconds - word.Time) / (end - word.Time), 0, 1);
        return part >= 1 ? new(sung, 0, sung) : new(sung - (1 - part) * word.Count, word.Count / (end - word.Time), sung);
    }
    public static Lyrics Parse(string? lrc, string? plain, double duration, string source, bool instrumental = false)
    {
        var result = new List<LyricLine>();
        double offset = 0;
        var offsetMatch = OffsetRegex().Match(lrc ?? "");
        if (offsetMatch.Success && double.TryParse(offsetMatch.Groups[1].Value, CultureInfo.InvariantCulture, out var ms)) offset = ms / 1000;
        foreach (var row in (lrc ?? "").Split('\n'))
        {
            if (ParseCredit(row, offset) is { } credit) { result.Add(credit); continue; }
            var stamps = StampRegex().Matches(row);
            if (stamps.Count == 0) continue;
            // Word-timed LRC puts a <mm:ss.xx> tag before each word; the tags are dropped, and the words are
            // kept so the line can light up as it is sung (Karaoke). The same words are kept with every line a row stamps.
            var words = WordTimedRows(row[(stamps[^1].Index + stamps[^1].Length)..], offset, out string text);
            foreach (Match stamp in stamps)
                result.Add(new(Math.Max(0, StampSeconds(stamp) + offset), text, words));
        }
        if (result.Count > 0)
            return InstrumentalNotice(result.Select(l => l.Text)) ? new([], true, source, true) : new(WithoutShortGaps([.. result.OrderBy(l => l.Seconds).Distinct()]), true, source, instrumental);
        var lines = (plain ?? "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToArray();
        if (lines.Length == 0) return new([], true, source, instrumental);
        if (InstrumentalNotice(lines)) return new([], true, source, true);
        // Plain lyrics have no timing information; retain their order for manual scrolling.
        return new(lines.Select(line => new LyricLine(0, line)).ToArray(), false, source, instrumental);
    }
    // A timestamp match carries minutes, seconds and an optional fraction; shared by the line and word tags.
    private static double StampSeconds(Match stamp)
    {
        double time = int.Parse(stamp.Groups[1].Value) * 60 + int.Parse(stamp.Groups[2].Value);
        if (stamp.Groups[3].Success) time += double.Parse("0." + stamp.Groups[3].Value, CultureInfo.InvariantCulture);
        return time;
    }
    private static LyricLine? ParseCredit(string row, double offset)
    {
        if (!row.TrimStart().StartsWith('{')) return null;
        try
        {
            using var json = JsonDocument.Parse(row);
            var root = json.RootElement;
            // TryGetDouble throws InvalidOperationException on a string or null, which JsonException does not cover:
            // check the kind first so a malformed "t" is skipped and the rest of the lyric still parses.
            if (!root.TryGetProperty("t", out var time) || time.ValueKind != JsonValueKind.Number || !time.TryGetDouble(out double milliseconds) || !double.IsFinite(milliseconds)
                || !root.TryGetProperty("c", out var parts) || parts.ValueKind != JsonValueKind.Array) return null;
            var text = string.Concat(parts.EnumerateArray().Where(p => p.ValueKind == JsonValueKind.Object)
                .Select(p => p.TryGetProperty("tx", out var tx) && tx.ValueKind == JsonValueKind.String ? tx.GetString() : "")).Trim();
            return text.Length == 0 ? null : new(Math.Max(0, milliseconds / 1000 + offset), text);
        }
        catch (JsonException) { return null; }
    }
    // Some LRC files put a blank line wherever a line ends before the next one starts, often less than a second ahead of it.
    // A blank line the next line follows within Gap seconds is dropped, so the line before it stays shown through the pause.
    private static List<LyricLine> WithoutShortGaps(List<LyricLine> lines)
    {
        var kept = new List<LyricLine>(lines.Count);
        double? next = null;
        for (int i = lines.Count - 1; i >= 0; i--)
        {
            bool blank = string.IsNullOrWhiteSpace(lines[i].Text);
            if (blank && next is { } start && start - lines[i].Seconds < Gap) continue;
            kept.Add(lines[i]);
            if (!blank) next = lines[i].Seconds;
        }
        kept.Reverse();
        return kept;
    }
    // Word-timed LRC puts a <mm:ss.xx> tag before each word, its time on the song's clock. The characters a word
    // covers run from its tag up to the next tag (or the line's end); a tag with no characters before the next one
    // is a time boundary that closes the word before it. The text before the first tag has no word time of its own;
    // it is kept in the line and carried by the first word so no character is lost from the shown line. Without tags
    // the whole line is returned as its text and no words.
    private static IReadOnlyList<LyricWord>? WordTimedRows(string seed, double offset, out string text)
    {
        var matches = WordTagRegex().Matches(seed);
        if (matches.Count == 0) { text = seed.Trim(); return null; }
        var words = new List<LyricWord>();
        var builder = new StringBuilder();
        // Everything before the first tag precedes any word time. Keep it in the text, and let the first word
        // carry those characters: it gets no invented time of its own, but its characters still sweep in order.
        int lead = matches[0].Index;
        builder.Append(seed, 0, lead);
        for (int i = 0; i < matches.Count; i++)
        {
            var match = matches[i];
            string fragment = seed[(match.Index + match.Length)..(i + 1 < matches.Count ? matches[i + 1].Index : seed.Length)];
            double time = Math.Max(0, StampSeconds(match) + offset);
            if (fragment.Length == 0)
            {
                // A tag with no text is the end of the word before it: give that word a duration so the sweep
                // crosses it until this boundary instead of finishing the moment the word starts.
                if (words.Count > 0 && words[^1].Duration <= 0 && time > words[^1].Time)
                    words[^1] = words[^1] with { Duration = time - words[^1].Time };
                continue;
            }
            words.Add(new LyricWord(time, fragment.Length + lead));
            lead = 0;
            builder.Append(fragment);
        }
        text = builder.ToString().Trim();
        // A line trimmed about its text is trimmed about its words as well, so they cover exactly the shown line:
        // the whitespace dropped at a side comes off the first (or last) word that carried it.
        if (words.Count > 0 && text.Length < builder.Length)
        {
            int droppedLead = 0;
            while (droppedLead < builder.Length && char.IsWhiteSpace(builder[droppedLead])) droppedLead++;
            int droppedTrail = 0;
            while (droppedTrail < builder.Length - droppedLead && char.IsWhiteSpace(builder[^(1 + droppedTrail)])) droppedTrail++;
            if (droppedLead > 0) words[0] = words[0] with { Count = Math.Max(0, words[0].Count - droppedLead) };
            if (droppedTrail > 0) words[^1] = words[^1] with { Count = Math.Max(0, words[^1].Count - droppedTrail) };
        }
        return words.Count > 0 ? words : null;
    }
    // NetEase yrc lyrics give a song word at a time. A row opens a line with its start and its whole length in
    // milliseconds, then each word with the time it is sung on the song's clock, how long it is sung and, after a
    // fixed third field, the word itself: [17400,2080](17400,300,0)被(17700,300,0)我. The words let a line light
    // up as it is sung (Karaoke). A row without a comma after its start is an ordinary LRC line, which some
    // replies mix into the yrc field.
    public static Lyrics ParseYrc(string? yrc, double duration, string source, bool instrumental = false)
    {
        if (string.IsNullOrWhiteSpace(yrc)) return new([], true, source, instrumental);
        double offset = 0;
        var offsetMatch = OffsetRegex().Match(yrc);
        if (offsetMatch.Success && double.TryParse(offsetMatch.Groups[1].Value, CultureInfo.InvariantCulture, out var ms)) offset = ms / 1000;
        static bool Milliseconds(string value, out double seconds)
        {
            seconds = 0;
            return long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long raw) && (seconds = raw / 1000d) >= 0;
        }
        var result = new List<LyricLine>();
        foreach (var row in yrc.Split('\n'))
        {
            if (ParseCredit(row, offset) is { } credit) { result.Add(credit); continue; }
            string line = row.Trim();
            if (line.Length == 0 || line[0] != '[' || line.IndexOf(']') < 0) continue;
            int close = line.IndexOf(']');
            string header = line[1..close];
            string tail = line[(close + 1)..];
            // A row without a comma holds an ordinary LRC line, kept without word timings.
            if (header.IndexOf(',') < 0)
            {
                var stamp = StampRegex().Match(line);
                if (!stamp.Success) continue;
                double time = int.Parse(stamp.Groups[1].Value) * 60 + int.Parse(stamp.Groups[2].Value);
                if (stamp.Groups[3].Success) time += double.Parse("0." + stamp.Groups[3].Value, CultureInfo.InvariantCulture);
                result.Add(new(Math.Max(0, time + offset), tail.Trim()));
                continue;
            }
            // A word's token holds the time it is sung and its duration, with a fixed third field; the word follows
            // it, from the token's end up to the next token or the row's end. The duration is kept with the word, so the
            // sweep can cross it a character at a time rather than lighting it whole (LyricSweep).
            var words = new List<LyricWord>();
            var builder = new StringBuilder();
            for (int position = 0; ;)
            {
                if (tail.IndexOf('(', position) != position) break;
                int tokenEnd = tail.IndexOf(')', position + 1);
                if (tokenEnd < 0) break;
                var fields = tail[(position + 1)..tokenEnd].Split(',');
                if (fields.Length < 2 || !Milliseconds(fields[0], out double at)) break;
                Milliseconds(fields[1], out double sung);
                int next = tail.IndexOf('(', tokenEnd + 1);
                string fragment = next < 0 ? tail[(tokenEnd + 1)..] : tail[(tokenEnd + 1)..next];
                position = next < 0 ? tail.Length : next;
                if (fragment.Length == 0) continue;
                words.Add(new LyricWord(Math.Max(0, at + offset), fragment.Length, sung));
                builder.Append(fragment);
            }
            if (words.Count == 0) continue;
            string text = builder.ToString();
            // A trailing space a line draws at its end is dropped with the word that carried it, so the words
            // cover exactly the shown line.
            int trailing = text.Length - text.TrimEnd(' ', '\t').Length;
            if (trailing > 0) { text = text[..^trailing]; words[^1] = words[^1] with { Count = Math.Max(0, words[^1].Count - trailing) }; }
            int comma = header.IndexOf(',');
            if (comma < 0 || text.Length == 0 || !Milliseconds(header[..comma], out double start)) continue;
            result.Add(new(Math.Max(0, start + offset), text, words));
        }
        if (result.Count > 0)
            return InstrumentalNotice(result.Select(line => line.Text)) ? new([], true, source, true) : new(WithoutShortGaps([.. result.OrderBy(line => line.Seconds).Distinct()]), true, source, instrumental);
        return new([], true, source, instrumental);
    }
    // QQ Music, NetEase and KuGou give a song without words a lyric of only credits ("作曲 : Yiruma") and a notice such as
    // "纯音乐，请欣赏" or "此歌曲为没有填词的纯音乐，请您欣赏"; such a lyric is the song's mark as instrumental. A notice worded
    // otherwise is not recognised, and its lines are shown as a lyric.
    private static bool InstrumentalNotice(IEnumerable<string> lines)
    {
        var texts = lines.Select(text => text.Trim()).Where(text => text.Length > 0).ToArray();
        static bool Notice(string text) => text.Contains("纯音乐", StringComparison.Ordinal) && text.Contains("欣赏", StringComparison.Ordinal);
        return texts.Any(Notice) && texts.All(text => Notice(text) || CreditRegex().IsMatch(text));
    }
    private static int TrimmedLength(string text)
    {
        int start = 0, end = text.Length;
        while (start < end && char.IsWhiteSpace(text[start])) start++;
        while (end > start && char.IsWhiteSpace(text[end - 1])) end--;
        return end - start;
    }
    [GeneratedRegex(@"\[offset:([+-]?\d+)\]", RegexOptions.IgnoreCase)] private static partial Regex OffsetRegex();
    [GeneratedRegex(@"\[(\d{1,3}):(\d{2})(?:[.:](\d{1,3}))?\]")] private static partial Regex StampRegex();
    [GeneratedRegex(@"<(\d{1,3}):(\d{2})(?:[.:](\d{1,3}))?>")] private static partial Regex WordTagRegex();
    [GeneratedRegex(@"\A[^:：]{1,16}[:：]")] private static partial Regex CreditRegex();
}

// The line on show does not go back for a small step back of the position. A player's new report often puts the position a
// little behind the clock BrimDeck ran on from the last one (Apple Music's whole seconds, see MediaRouting.FromWholeSeconds); just
// after a new line had started, the line before it came back for a moment and the new one followed again, and a lyric area that
// follows the line's length (DeckSettings.MusicLyricAutoWidth) shrank back and grew again with them. A step back of StepBack
// seconds or more before the line's start is a seek, and shows the earlier line. New lyrics (another instance) start afresh.
public sealed class LyricHold
{
    public const double StepBack = 1.5;
    private Lyrics? _lyrics;
    private int _index = -1;

    // index: the line the position falls in (-1 before the first); the line to show.
    public int Index(Lyrics lyrics, int index, double seconds)
    {
        if (ReferenceEquals(lyrics, _lyrics) && index < _index && _index < lyrics.Lines.Count && seconds > lyrics.Lines[_index].Seconds - StepBack)
            return _index;
        _lyrics = lyrics; _index = index;
        return index;
    }
}

public sealed partial class LyricsService : IDisposable
{
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly Dictionary<string, Lyrics> _cache = new();
    private readonly LinkedList<string> _order = new();
    private readonly object _cacheGate = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    // The requests of the lookup under way (FindAsync holds _gate) that got an answer, and those that got none (Offline). The
    // providers are asked at once (FindAll), so they are counted with Interlocked.
    private int _answered, _unanswered;
    // A lyric reply is a few kilobytes; a larger one is given up rather than read into memory.
    public const int MaxResponseBytes = 2 * 1024 * 1024;
    private const int MaxRedirects = 2;
    // appleLyricsFile keeps which Apple Music lyrics each song was matched to; none keeps it only in memory.
    // kugouLyricFolder: KuGou's lyric folder (KugouLyricFolder); none reads no lyrics KuGou keeps.
    // sodaQueueFile: Soda Music's queue file (SodaQueueFile by default).
    public LyricsService(HttpClient? http = null, Func<IEnumerable<string>>? appleCacheRoots = null, string? appleLyricsFile = null,
        Func<string>? queMusicSettings = null, Func<string?>? kugouLyricFolder = null, Func<string?>? sodaQueueFile = null)
    {
        _kugouLyricFolder = kugouLyricFolder ?? (() => null);
        _sodaQueueFile = sodaQueueFile ?? SodaQueueFile;
        _appleCacheRoots = appleCacheRoots ?? AppleCacheRoots;
        _queMusicSettings = queMusicSettings ?? QueMusicSettingsFile;
        _appleLyricsFile = appleLyricsFile;
        _ownsHttp = http is null;
        // Redirects are followed by Get, only to HTTPS on the same host.
        _http = http ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(8) };
    }
    public async Task<Lyrics> FindAsync(MediaTrack track, bool enabled, CancellationToken token)
    {
        if (!enabled) return Lyrics.Empty;
        // An exact NetEase ID also works while the player is still filling in the metadata used for searching.
        bool canSearch = !string.IsNullOrWhiteSpace(track.Title) && (!string.IsNullOrWhiteSpace(track.Artist) || track.Duration > TimeSpan.Zero);
        if (!canSearch && NeteaseSongId(track.SongId) == 0) return Lyrics.Empty;
        if (!track.IsQqMusic && !string.IsNullOrWhiteSpace(track.EmbeddedLyrics))
            return Lyrics.Parse(track.EmbeddedLyrics, null, track.Duration.TotalSeconds, track.Source);
        if (track.IsQueMusic)
        {
            var found = await FindQueMusic(track, token);
            if (found.Lyrics is { } local) return local;
            if (found.SongId.Length > 0) track = track with { SongId = found.SongId };
        }
        await _gate.WaitAsync(token);
        try
        {
            _answered = _unanswered = 0;
            string cacheKey = $"{track.Source}\n{track.SongCacheKey}";
            // A third-party result for Apple Music is kept only until Apple Music caches its own lyrics, and one for KuGou until
            // KuGou keeps its own; those are looked for first.
            bool hit;
            Lyrics? cached;
            lock (_cacheGate) hit = _cache.TryGetValue(cacheKey, out cached);
            var lyrics = track.IsKugou && (!hit || cached!.Source != KugouLocalSource) ? FindKugouLocal(track) : Lyrics.Empty;
            if (lyrics.Lines.Count > 0 || lyrics.Instrumental) { Remember(cacheKey, lyrics); return lyrics; }
            if (hit && (!track.IsAppleMusic || cached!.Source == AppleSource))
            {
                lock (_cacheGate) { _order.Remove(cacheKey); _order.AddLast(cacheKey); }
                return cached!;
            }
            // First the player's own lyrics: Apple Music's cache, and the lyrics KuGou, NetEase, QQ Music and Soda Music keep for the
            // song. A player without an ID (or without its own lyrics) has none of these.
            bool kugou = false, qq = false, netease = false;
            Func<CancellationToken, Task<Lyrics>>? own = null;
            if (track.IsAppleMusic) own = stop => FindApple(track, stop);
            else if (track.IsQqMusic) { own = stop => FindQq(track, stop); qq = true; }
            else if (NeteaseSongId(track.SongId) is > 0 and var id) { own = stop => FindNeteaseId(id, track.Duration.TotalSeconds, stop); netease = true; }
            else if (track.SongId.StartsWith("kugou:", StringComparison.Ordinal)) { own = stop => FindKugou(track, stop); kugou = true; }
            else if (track.IsSodaMusic) own = stop => FindSoda(track, stop);
            // A third-party result kept for Apple Music stays until Apple Music caches its own lyrics. A QQ song without its length
            // is not matched elsewhere yet: a preview reports the clip's length, which keeps other providers from taking the whole
            // song's lyrics for it.
            bool shared = canSearch && !(track.IsAppleMusic && hit) && !(track.IsQqMusic && track.Duration <= TimeSpan.Zero);
            (lyrics, bool expired) = await FindAll(track, own, shared, kugou, qq, netease, token);
            if (track.IsAppleMusic && hit && !Timed(lyrics)) lyrics = cached!;
            token.ThrowIfCancellationRequested();
            // An empty result can be a temporary provider failure. Do not keep it for the entire app session. No lyrics site
            // answering at all, by failing or within the lookup's limit, is told as offline, which is looked up again.
            int answered = Volatile.Read(ref _answered);
            if (lyrics.Lines.Count > 0 || lyrics.Instrumental) Remember(cacheKey, lyrics);
            else if (answered == 0 && (expired || Volatile.Read(ref _unanswered) > 0)) return lyrics with { Offline = true };
            return lyrics;
        }
        finally { _gate.Release(); }
    }
    // Lyrics that need no further search: timed ones, or a song known to have no words.
    private static bool Timed(Lyrics lyrics) => lyrics.Instrumental || lyrics.Synced && lyrics.Lines.Count > 0;
    // How long lyrics found by a provider wait for the providers before it in the order that have not answered yet. Providers
    // answer within about a second (measured); one that is down (QQ's search answered 500 after five seconds for over 40 minutes
    // on 2026-12-05, asked again on failure) holds the others no longer than this.
    internal static readonly TimeSpan PreferredWait = TimeSpan.FromSeconds(2);
    // The longest a whole lookup takes. A request waits 8 seconds and is asked once more, and a provider may ask a few in turn
    // (KuGou: its search, then each recording's lyric search and download), so a provider that does not answer is not waited for
    // past this: what the others found by then is taken.
    internal static readonly TimeSpan LookupLimit = TimeSpan.FromSeconds(10);
    // The player's own lyrics first, then the same providers in the same order for every player, leaving out one it has already
    // asked by the song's ID: KuGou, QQ Music and NetEase, whose catalogs hold most Chinese songs and many others, then LRCLIB.
    // Cloudy's NetEase title search waits for its exact ID to miss. Other providers start in parallel. The first in the order
    // with timed lyrics (or the player's QQ preview) is taken once every provider before it has answered, or once it has waited PreferredWait for
    // them; untimed lyrics (the player's own first) only when no provider has timed ones. Expired: LookupLimit passed first.
    private async Task<(Lyrics Lyrics, bool Expired)> FindAll(MediaTrack track, Func<CancellationToken, Task<Lyrics>>? own, bool shared, bool kugou, bool qq, bool netease, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        // A provider that fails in a way of its own gives no lyrics, the others still do.
        async Task<Lyrics> Ask(Func<CancellationToken, Task<Lyrics>> find)
        {
            try { return await find(stop.Token); }
            catch (Exception) { return Lyrics.Empty; }
        }
        var asked = new List<Task<Lyrics>>();
        var preferred = own is null ? null : Ask(own);
        if (preferred is not null) asked.Add(preferred);
        if (shared)
        {
            if (!kugou) asked.Add(Ask(ct => FindKugouSearch(track, ct)));
            if (!qq) asked.Add(Ask(ct => FindQq(track, ct)));
            if (!netease) asked.Add(Ask(ct => FindNetease(track, ct)));
            else if (preferred is not null && track.SongId.StartsWith("cloudy:", StringComparison.Ordinal))
                asked.Add(Ask(async ct =>
                {
                    var exact = await preferred;
                    if (exact.Instrumental || exact.Lines.Count > 0) return Lyrics.Empty;
                    ct.ThrowIfCancellationRequested();
                    return await FindNetease(track, ct, NeteaseSongId(track.SongId));
                }));
            asked.Add(Ask(ct => FindLrclib(track, ct)));
        }
        if (asked.Count == 0) return (Lyrics.Empty, false);
        static bool Taken(Lyrics lyrics, bool own) => Timed(lyrics) || own && lyrics.QqPreview;
        // The untimed lyrics of those that have answered, the player's own first.
        Lyrics Untimed() => asked.Where(task => task.IsCompleted).Select(task => task.Result).FirstOrDefault(lyrics => lyrics.Lines.Count > 0) ?? Lyrics.Empty;
        var limit = Task.Delay(LookupLimit, stop.Token);
        Task? patience = null;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                int found = -1;
                bool earlierPending = false;
                for (int i = 0; i < asked.Count && found < 0; i++)
                {
                    if (!asked[i].IsCompleted) earlierPending = true;
                    else if (Taken(asked[i].Result, asked[i] == preferred)) found = i;
                }
                if (found >= 0 && (!earlierPending || patience?.IsCompleted == true || limit.IsCompleted)) return (asked[found].Result, false);
                var pending = asked.Where(task => !task.IsCompleted).ToList<Task>();
                if (pending.Count == 0) return (Untimed(), false);
                if (limit.IsCompleted) return (Untimed(), true);
                if (found >= 0) pending.Add(patience ??= Task.Delay(PreferredWait, stop.Token));
                pending.Add(limit);
                await Task.WhenAny(pending);
            }
        }
        finally { stop.Cancel(); }
    }
    private void Remember(string cacheKey, Lyrics lyrics)
    {
        lock (_cacheGate)
        {
            _cache[cacheKey] = lyrics; _order.Remove(cacheKey); _order.AddLast(cacheKey);
            while (_order.Count > 80) { _cache.Remove(_order.First!.Value); _order.RemoveFirst(); }
        }
    }
    // Trims the lyrics cache down to maxCount entries (called by App.Memory.Trim); never blocks on in-flight HTTP lookups.
    public void TrimCache(int maxCount)
    {
        int cap = Math.Max(0, maxCount);
        lock (_cacheGate)
        {
            while (_order.Count > cap) { _cache.Remove(_order.First!.Value); _order.RemoveFirst(); }
            if (cap <= 16) _appleFileCache.Clear();
        }
    }
    // Releases lyric caches and folder watchers when Music/Lyrics are disabled (called by App.ReleaseUnused).
    public void Rest()
    {
        lock (_cacheGate)
        {
            _cache.Clear(); _order.Clear(); _appleFileCache.Clear();
            foreach (var watcher in _appleWatchers.Values) watcher.Dispose();
            _appleWatchers.Clear();
            _kugouWatcher?.Dispose(); _kugouWatcher = null;
        }
    }
    private async Task<JsonElement?> Get(string url, CancellationToken token)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            try
            {
                var address = new Uri(url);
                for (int redirects = 0; ; redirects++)
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, address);
                    request.Headers.UserAgent.ParseAdd("BrimDeck/0.1.0");
                    if (address.Host == "music.163.com") request.Headers.Referrer = new Uri("https://music.163.com/");
                    if (address.Host is "u.y.qq.com" or "c.y.qq.com" or "shc.y.qq.com") request.Headers.Referrer = new Uri("https://y.qq.com/");
                    using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                    Interlocked.Increment(ref _answered);
                    if ((int)response.StatusCode is >= 300 and < 400)
                    {
                        // Only to HTTPS on the same host, and only a few times: a lookup never ends up somewhere else.
                        if (redirects >= MaxRedirects || response.Headers.Location is not { } location) return null;
                        var next = location.IsAbsoluteUri ? location : new Uri(address, location);
                        if (next.Scheme != Uri.UriSchemeHttps || !string.Equals(next.Host, address.Host, StringComparison.OrdinalIgnoreCase)) return null;
                        address = next;
                        continue;
                    }
                    if (response.StatusCode == HttpStatusCode.NotFound) return null;
                    response.EnsureSuccessStatusCode();
                    if (response.Content.Headers.ContentLength > MaxResponseBytes) return null;
                    await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
                    var body = await ReadLimitedAsync(stream, timeout.Token);
                    if (body is null) return null;
                    // As a stream, which skips a byte order mark the way reading the response directly did.
                    using var json = JsonDocument.Parse(new MemoryStream(body, writable: false));
                    return json.RootElement.Clone();
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException || ex is OperationCanceledException && !token.IsCancellationRequested)
            {
                bool temporary = ex is JsonException or OperationCanceledException || ex is HttpRequestException http &&
                    (http.StatusCode is null or HttpStatusCode.RequestTimeout || (int)http.StatusCode >= 500);
                // A request that got no answer at all, the second time too: the site could not be reached.
                if (attempt != 0 && ex is OperationCanceledException or HttpRequestException { StatusCode: null }) Interlocked.Increment(ref _unanswered);
                if (attempt != 0 || !temporary) return null;
                await Task.Delay(200, token);
            }
        }
        return null;
    }
    // Asks every address at once: the first reply that is good, else the first reply, else null. The others are cancelled.
    private async Task<JsonElement?> GetFirst(IEnumerable<string> urls, Func<JsonElement, bool> good, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        async Task<JsonElement?> Ask(string url)
        {
            try { return await Get(url, stop.Token); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
        }
        var pending = urls.Select(Ask).ToList();
        JsonElement? first = null;
        try
        {
            while (pending.Count > 0)
            {
                var done = await Task.WhenAny(pending);
                pending.Remove(done);
                var reply = await done;
                if (reply is { } value && good(value)) return value;
                first ??= reply;
            }
            return first;
        }
        finally { stop.Cancel(); }
    }
    // The reply, or null once it is larger than MaxResponseBytes, whatever its declared length said.
    private static async Task<byte[]?> ReadLimitedAsync(Stream stream, CancellationToken token)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[16384];
        int read;
        while ((read = await stream.ReadAsync(chunk, token)) > 0)
        {
            if (buffer.Length + read > MaxResponseBytes) return null;
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }
    private static string Str(JsonElement element, string name) => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
    private static double Num(JsonElement element, string name) => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) ? number : 0;
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int LCMapStringEx(string locale, uint flags, string source, int sourceLength,
        StringBuilder destination, int destinationLength, IntPtr version, IntPtr reserved, IntPtr sortHandle);
    // LCMAP_SIMPLIFIED_CHINESE.
    private const uint SimplifiedChinese = 0x02000000;
    private static string Simplify(string value)
    {
        if (value.Length == 0) return value;
        var result = new StringBuilder(value.Length + 1);
        return LCMapStringEx("zh-CN", SimplifiedChinese, value, -1, result, result.Capacity, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero) > 0 ? result.ToString() : value;
    }

    private static string Normalize(string value) => NormalizeRegex().Replace(value, "").ToUpperInvariant();
    // Players and providers write one name in either script (李耀陽, 李耀阳); names are compared in simplified Chinese.
    private static string MatchText(string value) => Normalize(Simplify(value));

    // How well a provider's song fits the track; a lower one fits better. Title 0: the same title; 1: the same title once a
    // note at the end of either is removed ("(Live)", "【DJ版】", "- Remastered 2011", "feat. …"), that is another version of
    // the song, taken only when no result has the title itself. Artists 0: all the track's artists; 1: some of them.
    private readonly record struct Fit(int Title, int Artists, double Gap);
    // A song whose title marks it as without words ("(伴奏)", "Instrumental") is not the sung track (measured: an accompaniment
    // lasts as long as the song to the second, so the length does not tell them apart).
    [GeneratedRegex(@"[\s\p{P}\p{S}]")] private static partial Regex NormalizeRegex();
    [GeneratedRegex(@"伴奏|纯音乐|instrumental|karaoke|off\s*vocal", RegexOptions.IgnoreCase)] private static partial Regex WordlessRegex();
    [GeneratedRegex(@"\s*(?:\([^()]*\)|（[^（）]*）|\[[^\[\]]*\]|【[^【】]*】)\s*$")] private static partial Regex TrailingNoteRegex();
    [GeneratedRegex(@"\s+(?:feat\.?|ft\.|featuring)\s.*$", RegexOptions.IgnoreCase)] private static partial Regex FeaturedNoteRegex();
    [GeneratedRegex(@"\s[-–—]\s.*(?:remaster|live|version|edit|mix|mono|stereo|acoustic|版|现场|重制)[^-–—]*$", RegexOptions.IgnoreCase)] private static partial Regex VersionNoteRegex();
    [GeneratedRegex(@"\s*(?:[/、,，&;；]|\s(?:feat\.?|ft\.|featuring)\s)\s*", RegexOptions.IgnoreCase)] private static partial Regex ArtistSplitRegex();
    [GeneratedRegex(@"\A[0-9]{1,16}\z")] private static partial Regex NumericIdRegex();
    private static string BareTitle(string title)
    {
        string text = title.Trim();
        while (true)
        {
            string next = VersionNoteRegex().Replace(FeaturedNoteRegex().Replace(TrailingNoteRegex().Replace(text, ""), ""), "").Trim();
            // A title that is all note ("(Untitled)") stays as it is.
            if (next == text || next.Length == 0) return text;
            text = next;
        }
    }
    private static string[] ArtistNames(string artist) => [.. ArtistSplitRegex().Split(artist)
        .Select(MatchText).Where(name => name.Length > 0).Distinct()];
    // seconds: the song's length at the provider. A track with no artist (some players report none) is told by its title and
    // length alone; FindAsync asks for none without a length.
    private static Fit? FitOf(MediaTrack track, string title, string artist, double seconds)
    {
        double gap = 0;
        if (track.Duration.TotalSeconds > 0 && (gap = Math.Abs(seconds - track.Duration.TotalSeconds)) > 2) return null;
        if (WordlessRegex().IsMatch(title) && !WordlessRegex().IsMatch(track.Title)) return null;
        string expected = MatchText(track.Title), found = MatchText(title);
        int titleFit = expected.Length > 0 && expected == found ? 0 : MatchText(BareTitle(track.Title)) is { Length: > 0 } bare && bare == MatchText(BareTitle(title)) ? 1 : -1;
        if (titleFit < 0) return null;
        var names = ArtistNames(track.Artist);
        if (names.Length == 0) return new(titleFit, 0, gap);
        var theirs = ArtistNames(artist);
        int shared = names.Count(name => theirs.Any(other => other.Contains(name, StringComparison.Ordinal) || name.Contains(other, StringComparison.Ordinal)));
        return shared == 0 ? null : new(titleFit, shared == names.Length ? 0 : 1, gap);
    }
    // The items that fit the track, the best first; items that fit equally keep their order.
    private static IEnumerable<T> Fitting<T>(MediaTrack track, IEnumerable<T> items, Func<T, (string Title, string Artist, double Seconds)> song) =>
        items.Select(item => (Item: item, Fit: song(item) is var (title, artist, seconds) ? FitOf(track, title, artist, seconds) : null))
            .Where(row => row.Fit is not null).OrderBy(row => row.Fit!.Value.Title).ThenBy(row => row.Fit!.Value.Artists).ThenBy(row => row.Fit!.Value.Gap)
            .Select(row => row.Item);
    // The words to search a provider with: the title, then the artist when the player reported one.
    private static string SearchWords(MediaTrack track) => (track.Title + " " + track.Artist).Trim();
    // Cloudy reports NetEase IDs for online songs and matched downloads, and negative IDs for unmatched local files.
    private static long NeteaseSongId(string songId)
    {
        var number = songId.StartsWith("cloudy:", StringComparison.Ordinal) ? songId.AsSpan("cloudy:".Length)
            : songId.StartsWith("netease:", StringComparison.Ordinal) ? songId.AsSpan("netease:".Length) : default;
        return long.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out long id) && id > 0 ? id : 0;
    }
    private async Task<Lyrics> FindNeteaseId(long id, double duration, CancellationToken token)
    {
        // lv, kv, tv and yv name the lyric versions the caller already holds; the reply leaves out a version that is
        // not newer. lv=1 therefore received an empty lyric for every song still at its first version (measured), and
        // yv asks for the word-timed yrc the same way.
        var data = await Get($"https://music.163.com/api/song/lyric?id={id}&lv=-1&kv=-1&tv=-1&yv=-1", token);
        if (data is not { ValueKind: JsonValueKind.Object } value) return Lyrics.Empty;
        // NetEase marks a song without words; its lyric then holds only credits and a notice.
        if (value.TryGetProperty("pureMusic", out var pure) && pure.ValueKind == JsonValueKind.True) return new([], true, "网易云音乐", true);
        // The word-timed lyric (yrc, or klyric in older replies) wins over the plain one when it has words; the plain
        // lrc is the fallback for a song without word timings.
        static string WordTimed(JsonElement root, string name) => root.TryGetProperty(name, out var entry) ? Str(entry, "lyric") : "";
        string wordTimed = WordTimed(value, "yrc");
        if (wordTimed.Length == 0) wordTimed = WordTimed(value, "klyric");
        if (wordTimed.Length > 0)
        {
            var karaoke = Lyrics.ParseYrc(wordTimed, duration, "网易云音乐");
            if (karaoke.Lines.Count > 0 || karaoke.Instrumental) return karaoke;
        }
        return value.TryGetProperty("lrc", out var lrc) ? Lyrics.Parse(Str(lrc, "lyric"), null, duration, "网易云音乐") : Lyrics.Empty;
    }
    private async Task<Lyrics> FindLrclib(MediaTrack track, CancellationToken token)
    {
        string query = $"track_name={Uri.EscapeDataString(track.Title)}&artist_name={Uri.EscapeDataString(track.Artist)}";
        Lyrics Parse(JsonElement value) => Lyrics.Parse(Str(value, "syncedLyrics"), Str(value, "plainLyrics"), track.Duration.TotalSeconds, "LRCLIB",
            value.TryGetProperty("instrumental", out var instrumental) && instrumental.ValueKind == JsonValueKind.True);
        // The exact lookup names the artist; a track without one is only searched for.
        if (track.Artist.Trim().Length > 0)
        {
            string duration = track.Duration.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture);
            var exact = await Get($"https://lrclib.net/api/get?{query}&album_name={Uri.EscapeDataString(track.Album)}&duration={duration}", token);
            if (exact is { ValueKind: JsonValueKind.Object } row && FitOf(track, Str(row, "trackName"), Str(row, "artistName"), Num(row, "duration")) is { Title: 0 })
            { var lyrics = Parse(row); if (lyrics.Lines.Count > 0 || lyrics.Instrumental) return lyrics; }
        }
        var search = await Get("https://lrclib.net/api/search?" + query, token);
        if (search is { ValueKind: JsonValueKind.Array } list)
            foreach (var item in Fitting(track, list.EnumerateArray().OrderByDescending(v => Str(v, "syncedLyrics").Length > 0), v => (Str(v, "trackName"), Str(v, "artistName"), Num(v, "duration"))))
            { var lyrics = Parse(item); if (lyrics.Lines.Count > 0 || lyrics.Instrumental) return lyrics; }
        return Lyrics.Empty;
    }
    private async Task<Lyrics> FindNetease(MediaTrack track, CancellationToken token, long skipId = 0)
    {
        var search = await Get("https://music.163.com/api/search/get/web?type=1&limit=8&s=" + Uri.EscapeDataString(SearchWords(track)), token);
        // Abroad replies put an opaque string in "result" instead of the song list; probing that string throws.
        if (search is not { ValueKind: JsonValueKind.Object } root || !root.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object
            || !result.TryGetProperty("songs", out var songs) || songs.ValueKind != JsonValueKind.Array) return Lyrics.Empty;
        static string Artists(JsonElement song) => song.TryGetProperty("artists", out var artists) && artists.ValueKind == JsonValueKind.Array ? string.Join(" / ", artists.EnumerateArray().Select(a => Str(a, "name"))) : "";
        foreach (var song in Fitting(track, songs.EnumerateArray().Where(song => song.TryGetProperty("id", out _)), song => (Str(song, "name"), Artists(song), Num(song, "duration") / 1000)))
        {
            if (!long.TryParse(song.GetProperty("id").ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out long id) || id <= 0 || id == skipId) continue;
            var lyrics = await FindNeteaseId(id, track.Duration.TotalSeconds, token);
            if (lyrics.Lines.Count > 0 || lyrics.Instrumental) return lyrics;
        }
        return Lyrics.Empty;
    }
    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
        Rest();
    }
}
