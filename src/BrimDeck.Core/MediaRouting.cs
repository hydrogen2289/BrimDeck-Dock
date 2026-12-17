namespace BrimDeck.Core;

public enum MediaDispatchResult { Unavailable, Sent, Uncertain }

public static class MediaRouting
{
    // Only an operation known not to have been sent may fall through to another transport.
    public static async Task<bool> DispatchAsync(Func<Task<MediaDispatchResult>> dedicated, Func<Task<bool>> system)
        => await dedicated() switch
        {
            MediaDispatchResult.Sent => true,
            MediaDispatchResult.Unavailable => await system(),
            _ => false
        };

    // Players join several artists differently ("A / B" in NetEase's log, "A/B" or "A, B" elsewhere), and
    // NetEase's SMTC session names only the first artist of a song its log lists in full (measured:
    // "<artist>" against "<artist> / <featured>"). Neither the separators nor a list that only adds
    // artists makes a different song; a different artist does.
    public static bool SameSong(MediaTrack a, MediaTrack b) =>
        string.Equals(a.Title.Trim(), b.Title.Trim(), StringComparison.OrdinalIgnoreCase) && SameArtists(a.Artist, b.Artist);
    private static bool SameArtists(string a, string b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return true;
        if (string.Equals(Joined(a), Joined(b), StringComparison.OrdinalIgnoreCase)) return true;
        var first = Names(a); var second = Names(b);
        return first.Count > 0 && second.Count > 0 && (first.IsSubsetOf(second) || second.IsSubsetOf(first));
    }
    private static readonly char[] ArtistSeparators = ['/', ',', '\u3001', '&', ';', '\uFF0F', '\uFF0C', '\uFF06', '\uFF1B'];
    private static string Joined(string value) => string.Concat(value.Where(c => !char.IsWhiteSpace(c) && Array.IndexOf(ArtistSeparators, c) < 0));
    private static HashSet<string> Names(string value) => value.Split(ArtistSeparators, StringSplitOptions.RemoveEmptyEntries)
        .Select(Joined).Where(name => name.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);

    // Whether NetEase's log is on the song its SMTC session reports. The two write a title independently,
    // so full-width forms, spacing and a version suffix such as "(Live)" on one side still match.
    public static bool LogMatchesSession(MediaTrack log, MediaTrack system) =>
        !string.IsNullOrWhiteSpace(log.Title) && (SameSong(log, system) || SimilarTitle(log.Title, system.Title) && SameArtists(log.Artist, system.Artist));
    private static bool SimilarTitle(string a, string b)
    {
        string x = Folded(a), y = Folded(b);
        if (x.Length == 0 || y.Length == 0) return false;
        if (string.Equals(x, y, StringComparison.OrdinalIgnoreCase)) return true;
        var (shorter, longer) = x.Length < y.Length ? (x, y) : (y, x);
        return longer.StartsWith(shorter, StringComparison.OrdinalIgnoreCase) && "([{<-\u3010\u300A\u300C".Contains(longer[shorter.Length]);
    }
    private static string Folded(string value) => string.Concat(value.Normalize(System.Text.NormalizationForm.FormKC).Where(c => !char.IsWhiteSpace(c)));

    // NetEase's song/detail fills only what the live source left blank. It knows a song's full artist list and album from
    // its id, but not what is playing now: a detail fetched a moment ago may belong to the previous song if the id is stale.
    // So the id must match exactly, the title is never replaced, and an artist or album already reported is kept as is.
    public static MediaTrack FillDetails(MediaTrack primary, NeteaseSongDetails? details)
    {
        if (details is null || primary.SongId != "netease:" + details.Id) return primary;
        return primary with
        {
            Artist = string.IsNullOrWhiteSpace(primary.Artist) ? details.Artist : primary.Artist,
            Album = string.IsNullOrWhiteSpace(primary.Album) ? details.Album : primary.Album
        };
    }
    // Whether after is before with only a blank artist or album filled in (FillDetails): the same song of the same player,
    // so lyrics found for before still belong to it.
    public static bool OnlyDetailsFilled(MediaTrack before, MediaTrack after)
    {
        static bool Filled(string was, string now) => was == now || string.IsNullOrWhiteSpace(was);
        return before.Id == after.Id && before.SongId.StartsWith("netease:", StringComparison.Ordinal) && before.SongId == after.SongId
            && before.Title == after.Title && before.Duration == after.Duration && before.EmbeddedLyrics == after.EmbeddedLyrics
            && Filled(before.Artist, after.Artist) && Filled(before.Album, after.Album);
    }

    // A supplement owns only these three controls. It cannot replace metadata, time,
    // modes, or state, even while the primary is waiting for the next song to load.
    public static MediaTrack Merge(MediaTrack primary, MediaTrack? controls) => primary with
    {
        CanToggle = primary.CanToggle || controls?.CanToggle == true,
        CanPrevious = !primary.PreviousRestricted && (primary.CanPrevious || controls?.CanPrevious == true),
        CanNext = primary.CanNext || controls?.CanNext == true
    };

    // NetEase without full control, with its SMTC switched on: the session reports a skip about 60 ms
    // after it happens (measured in the player's own log), so it supplies the song, its artwork and its
    // state. The log still supplies what the session lacks for the same song: its id, album, timeline and
    // the FM restriction. A session without a title leaves the log in charge, as before.
    public static MediaTrack PreferSystem(MediaTrack log, MediaTrack? system)
    {
        if (system is null || string.IsNullOrWhiteSpace(system.Title)) return Merge(log, system);
        bool same = LogMatchesSession(log, system);
        // The log's position is exact for its song; the session's is used only when the log is on another song.
        var time = same && log.HasTimeline ? log : system.HasTimeline ? system : null;
        return new MediaTrack
        {
            // Once the log is on the session's song it names the song: its artist list is complete.
            Id = log.Id, Source = log.Source, Title = same ? log.Title : system.Title, Artist = same && log.Artist.Length > 0 ? log.Artist : system.Artist,
            Album = system.Album.Length == 0 && same ? log.Album : system.Album,
            SongId = same ? log.SongId : "", EmbeddedLyrics = same ? log.EmbeddedLyrics : "",
            CurrentLyric = same ? log.CurrentLyric : null, CurrentLyricStart = same ? log.CurrentLyricStart : null,
            State = system.State == MediaState.Unknown && same ? log.State : system.State,
            IsNeteaseLog = true, PreviousRestricted = log.PreviousRestricted,
            PositionKnown = time?.PositionKnown ?? false,
            // Until the log reaches the session's song, nothing has reported where that song is.
            TimelinePending = time is null && (!same || log.TimelinePending),
            Start = time?.Start ?? TimeSpan.Zero, End = time?.End ?? TimeSpan.Zero, MinSeek = time?.MinSeek ?? TimeSpan.Zero, MaxSeek = time?.MaxSeek ?? TimeSpan.Zero,
            ReportedPosition = time?.ReportedPosition ?? TimeSpan.Zero, PositionAt = time?.PositionAt ?? system.PositionAt, Rate = time?.Rate ?? 1,
            CanToggle = log.CanToggle || system.CanToggle,
            CanPrevious = !log.PreviousRestricted && (log.CanPrevious || system.CanPrevious),
            CanNext = log.CanNext || system.CanNext
        };
    }

    // Apple Music's session reports "<artist> — <album>" as the artist and leaves the album empty (measured with
    // version 1.1540.23042.0: "伍佰 & China Blue — 泪桥 - Single"). The first dash ends the artist.
    public static (string Artist, string Album) SessionArtistAlbum(string appId, string artist, string album)
    {
        const string separator = " — ";
        if (album.Length > 0 || !IsAppleMusic(appId)) return (artist, album);
        int dash = artist.IndexOf(separator, StringComparison.Ordinal);
        return dash > 0 ? (artist[..dash], artist[(dash + separator.Length)..]) : (artist, album);
    }
    public static bool IsAppleMusic(string appId) => appId.Contains("applemusic", StringComparison.OrdinalIgnoreCase);

    // Apple Music reports its position in whole seconds, stamped with the time of the report, two to four times a
    // second (measured: 2.000 at :57.677, 2.000 at :58.219, 3.000 at :58.433). A report of n seconds at t places the song's
    // start, when it was at zero, after t - n - 1 and no later than t - n. Each report of the same playing song narrows that
    // span (to 0.28 seconds within seven seconds, measured), and the position is taken from its middle; taking each report
    // as it came would leave the position up to a second behind and move the progress bar back and forth. A report outside
    // the span is a seek or a new start, and begins a new span.
    // A report that falls outside the span by no more than WholeSecondJitter widens the span to reach it instead of beginning a
    // new one, which would move the position by up to half a second; the span stays at most a second wide. How far Apple
    // Music's stamps stray was not measured. A seek that moves the start by just over a second is taken the same way.
    public static readonly TimeSpan WholeSecondJitter = TimeSpan.FromMilliseconds(150);
    public sealed record WholeSecondStart(MediaTrack Song, DateTimeOffset Earliest, DateTimeOffset Latest);
    public static (MediaTrack Track, WholeSecondStart? Start) FromWholeSeconds(WholeSecondStart? known, MediaTrack read)
    {
        var reported = read.ReportedPosition - read.Start;
        if (read is not { State: MediaState.Playing, HasTimeline: true, Rate: 1 } || reported.Ticks % TimeSpan.TicksPerSecond != 0) return (read, null);
        var latest = read.PositionAt - reported;
        var earliest = latest - TimeSpan.FromSeconds(1);
        if (known is not null && known.Song.Duration == read.Duration && SameSong(known.Song, read))
        {
            if (known.Earliest < latest && earliest < known.Latest)
            {
                if (known.Earliest > earliest) earliest = known.Earliest;
                if (known.Latest < latest) latest = known.Latest;
            }
            else if (latest <= known.Earliest && known.Earliest - latest <= WholeSecondJitter)
            {
                earliest = latest;
                latest = known.Latest - earliest > TimeSpan.FromSeconds(1) ? earliest + TimeSpan.FromSeconds(1) : known.Latest;
            }
            else if (earliest >= known.Latest && earliest - known.Latest <= WholeSecondJitter)
            {
                latest = earliest;
                earliest = latest - known.Earliest > TimeSpan.FromSeconds(1) ? latest - TimeSpan.FromSeconds(1) : known.Earliest;
            }
        }
        var middle = earliest + (latest - earliest) / 2;
        return (read with { ReportedPosition = read.Start + (read.PositionAt - middle) }, new(read, earliest, latest));
    }

    // One of the player's audio sessions as the level meter reads it: its process, whether it is active, and its peak meter.
    public readonly record struct AudioSessionCandidate(uint ProcessId, string ProcessName, bool Active, float Peak = 0)
    {
        public bool Sounds => Peak > SoundingPeak;
    }
    // A session's peak meter above this is taken as sound (NaN is not).
    public const float SoundingPeak = 0.005f;

    // The process whose sound is captured: one that sounds, then one that is active, then the process the player's sound is
    // known to come from (MediaAppTarget.ProcessName: AMPLibraryAgent for Apple Music, not its window's AppleMusic), in that
    // order; the first listed among equals. Null when there is none.
    public static uint? PickAudioSession(IReadOnlyList<AudioSessionCandidate> sessions, string preferredProcess)
    {
        int Rank(AudioSessionCandidate s) => (s.Sounds ? 4 : 0) + (s.Active ? 2 : 0)
            + (preferredProcess.Length > 0 && string.Equals(s.ProcessName, preferredProcess, StringComparison.OrdinalIgnoreCase) ? 1 : 0);
        uint? best = null; int bestRank = -1;
        foreach (var s in sessions)
            if (Rank(s) is var rank && rank > bestRank) { best = s.ProcessId; bestRank = rank; }
        return best;
    }

    public enum AudioCaptureAction { Keep, Switch, FallbackToPeak }
    // Unreadable: the captured process's own session sounds while its capture hears nothing, so capturing it again would not help.
    public readonly record struct SilentCaptureDecision(AudioCaptureAction Action, uint? ProcessId = null, bool Unreadable = false);

    // What the level meter does while the capture hears nothing (captured null: the session peaks drive the bars). A session
    // that sounds in another process not found unreadable before is captured instead, so a sound that comes from a process other
    // than the one chosen (or from a session opened later) is found. When only the captured process or unreadable ones sound,
    // the session peaks drive the bars. When nothing sounds (paused, or between songs) the capture stays.
    public static SilentCaptureDecision EvaluateSilentCapture(IReadOnlyList<AudioSessionCandidate> sessions, uint? captured, IReadOnlySet<uint> unreadable,
        string preferredProcess)
    {
        bool capturedSounds = false, sounds = false;
        var others = new List<AudioSessionCandidate>();
        foreach (var s in sessions)
        {
            if (!s.Sounds) continue;
            sounds = true;
            if (s.ProcessId == captured) capturedSounds = true;
            else if (!unreadable.Contains(s.ProcessId)) others.Add(s);
        }
        if (PickAudioSession(others, preferredProcess) is { } next) return new(AudioCaptureAction.Switch, next, capturedSounds);
        if (sounds && captured is not null) return new(AudioCaptureAction.FallbackToPeak, null, capturedSounds);
        return new(AudioCaptureAction.Keep);
    }

    // Apple Music reports a pause right after its position is changed and plays on half a second later (measured: Paused
    // 80 ms after the seek, Playing again 500 ms after that). Within SeekSettle of a seek BrimDeck made, a pause read while
    // the same song was playing is that pause, and the playing track is kept; a real pause shows once the time is over.
    public static readonly TimeSpan SeekSettle = TimeSpan.FromSeconds(1.5);
    public static bool SettlingAfterSeek(MediaTrack known, MediaTrack read, DateTimeOffset? seekAt, DateTimeOffset now) =>
        seekAt is { } at && now - at >= TimeSpan.Zero && now - at < SeekSettle &&
        known.State == MediaState.Playing && read.State == MediaState.Paused && SameSong(known, read);
}
