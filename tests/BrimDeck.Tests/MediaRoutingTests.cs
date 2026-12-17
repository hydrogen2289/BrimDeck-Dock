using BrimDeck.Core;

internal static class MediaRoutingTests
{
    public static async Task Run(Action<string, bool> check)
    {
        int directCalls = 0, systemCalls = 0;
        async Task<bool> Route(MediaDispatchResult result) => await MediaRouting.DispatchAsync(
            () => { directCalls++; return Task.FromResult(result); },
            () => { systemCalls++; return Task.FromResult(true); });
        check("DispatchAsync avoids fallback on Sent, falls back once on Unavailable, and never retries Uncertain",
            await Route(MediaDispatchResult.Sent) && directCalls == 1 && systemCalls == 0
            && await Route(MediaDispatchResult.Unavailable) && directCalls == 2 && systemCalls == 1
            && !await Route(MediaDispatchResult.Uncertain) && directCalls == 3 && systemCalls == 1);

        var primary = new MediaTrack { Id = "netease:1", Source = "网易云音乐", Title = "Song A", Artist = "Artist", PositionKnown = false,
            TimelinePending = true, State = MediaState.Unknown, CanPrevious = true };
        var controls = new MediaTrack { Title = "Song B", Artist = "Other", Album = "Wrong album", End = TimeSpan.FromMinutes(3),
            ReportedPosition = TimeSpan.FromSeconds(30), State = MediaState.Playing, CanToggle = true, CanNext = true, CanSeek = true,
            CanShuffle = true, CanRepeat = true, Shuffle = true, Repeat = MediaRepeat.Track };
        var merged = MediaRouting.Merge(primary, controls);
        check("Merge supplements basic playback controls without leaking metadata, state, timeline, or modes",
            merged.CanToggle && merged.CanNext && merged.CanPrevious && !merged.CanSeek && !merged.CanShuffle && !merged.CanRepeat
            && merged.Title == "Song A" && merged.Artist == "Artist" && merged.Album == "" && merged.State == MediaState.Unknown && merged.Id == primary.Id
            && !merged.HasTimeline && merged.TimelinePending && merged.Duration == TimeSpan.Zero
            && !merged.Shuffle && merged.Repeat == MediaRepeat.None && MediaRouting.Merge(primary, null) == primary);
        check("Merge honors FM PreviousRestricted even when SMTC advertises previous",
            !MediaRouting.Merge(primary with { PreviousRestricted = true }, controls with { CanPrevious = true }).CanPrevious);

        var log = new MediaTrack { Id = "netease:7", Source = "网易云音乐", Title = "旧歌", Artist = "A / B", Album = "专辑", SongId = "netease:1", State = MediaState.Playing,
            End = TimeSpan.FromMinutes(3), ReportedPosition = TimeSpan.FromSeconds(100), PositionKnown = true, IsNeteaseLog = true };
        var smtc = new MediaTrack { Id = "system:x", Title = "新歌", Artist = "C", State = MediaState.Playing, CanToggle = true, CanNext = true, CanPrevious = true,
            PositionKnown = false, Shuffle = true, CanSeek = true, CanShuffle = true };
        var ahead = MediaRouting.PreferSystem(log, smtc);
        check("PreferSystem lets NetEase SMTC lead on a new song without adding seek or modes",
            ahead is { Title: "新歌", Artist: "C", Id: "netease:7", Source: "网易云音乐", SongId: "", IsNeteaseLog: true, State: MediaState.Playing }
            && !ahead.HasTimeline && ahead.TimelinePending && !ahead.CanSeek && !ahead.CanShuffle && !ahead.Shuffle && ahead.CanNext && ahead.CanToggle);

        var caught = MediaRouting.PreferSystem(log with { Title = "新歌", Artist = "C", SongId = "netease:2", ReportedPosition = TimeSpan.FromSeconds(1) }, smtc with { State = MediaState.Unknown });
        check("PreferSystem merges log id/album/timeline once caught up, lets SMTC state win, ignores blank titles, and keeps FM restriction",
            caught is { SongId: "netease:2", Album: "专辑", State: MediaState.Playing } && caught.HasTimeline && caught.ReportedPosition == TimeSpan.FromSeconds(1)
            && MediaRouting.PreferSystem(log with { Title = "新歌", Artist = "C" }, smtc with { State = MediaState.Paused }).State == MediaState.Paused
            && MediaRouting.PreferSystem(log, smtc with { Title = " " }) is { Title: "旧歌", SongId: "netease:1" }
            && !MediaRouting.PreferSystem(log with { PreviousRestricted = true }, smtc).CanPrevious);

        check("SameSong normalizes artist separators and allows artist subset matches",
            MediaRouting.SameSong(log, log with { Artist = "A/B" }) && MediaRouting.SameSong(log, log with { Artist = "A、B" })
            && !MediaRouting.SameSong(log, log with { Artist = "A / C" })
            && MediaRouting.SameSong(log with { Artist = "A" }, log) && MediaRouting.SameSong(log, log with { Artist = "B" })
            && !MediaRouting.SameSong(log with { Artist = "C" }, log));

        // Measured: NetEase's SMTC session names only the first artist while the log lists all artists.
        var logFull = log with { Title = "\u6625\u96EA", Artist = "\u5468\u6DF1 / Terry Zhong", SongId = "netease:2137074704", State = MediaState.Paused,
            End = TimeSpan.FromSeconds(208), ReportedPosition = TimeSpan.FromSeconds(6) };
        var smtcFirst = smtc with { Title = "\u6625\u96EA", Artist = "\u5468\u6DF1", State = MediaState.Paused };
        var spring = MediaRouting.PreferSystem(logFull, smtcFirst);
        check("PreferSystem retains log timeline and full artists when SMTC names only the first artist, matching width/suffix variants and rejecting different songs",
            spring.HasTimeline && spring.Duration == TimeSpan.FromSeconds(208) && spring.ReportedPosition == TimeSpan.FromSeconds(6)
            && !spring.TimelinePending && spring.SongId == "netease:2137074704"
            && spring is { Title: "\u6625\u96EA", Artist: "\u5468\u6DF1 / Terry Zhong", State: MediaState.Paused }
            && MediaRouting.PreferSystem(logFull, smtcFirst with { Title = "\u6625\u96EA (Live)" }).HasTimeline
            && MediaRouting.PreferSystem(logFull with { Title = "Song\u3000A" }, smtcFirst with { Title = "\uFF33\uFF4F\uFF4E\uFF47 A" }).HasTimeline
            && !MediaRouting.PreferSystem(logFull, smtcFirst with { Title = "\u6625\u96EA\u4E4B\u540E" }).HasTimeline
            && !MediaRouting.PreferSystem(logFull, smtcFirst with { Artist = "\u5176\u4ED6" }).HasTimeline);

        // Measured: Apple Music reports "<artist> — <album>" as artist with an empty album.
        const string apple = "AppleInc.AppleMusicWin_nzyj5cx40ttqa!App";
        check("SessionArtistAlbum splits Apple Music on the first em-dash only when album is empty and leaves other players intact",
            MediaRouting.SessionArtistAlbum(apple, "\u4F0D\u4F70 & China Blue \u2014 \u6CEA\u6865 (\"Rock Star 1\" Live) - Single", "")
                == ("\u4F0D\u4F70 & China Blue", "\u6CEA\u6865 (\"Rock Star 1\" Live) - Single")
            && MediaRouting.SessionArtistAlbum(apple, "Artist \u2014 Album \u2014 Deluxe", "") == ("Artist", "Album \u2014 Deluxe")
            && MediaRouting.SessionArtistAlbum(apple, "Artist", "") == ("Artist", "")
            && MediaRouting.SessionArtistAlbum(apple, "Artist \u2014 Album", "Album") == ("Artist \u2014 Album", "Album")
            && MediaRouting.SessionArtistAlbum("SpotifyAB.SpotifyMusic_zpdnekdrzrea0!Spotify", "Artist \u2014 Album", "") == ("Artist \u2014 Album", ""));

        // Whole-second timeline narrowing from real Apple Music measurements.
        var t0 = new DateTimeOffset(2026, 10, 25, 23, 40, 57, 677, TimeSpan.Zero);
        var known = new MediaTrack { Title = "Song", Artist = "Artist", State = MediaState.Playing, PositionKnown = true,
            End = TimeSpan.FromSeconds(245), ReportedPosition = TimeSpan.FromSeconds(2), PositionAt = t0 };
        MediaTrack Report(MediaTrack track, int seconds, DateTimeOffset at) => track with { ReportedPosition = TimeSpan.FromSeconds(seconds), PositionAt = at };
        var (first, span) = MediaRouting.FromWholeSeconds(null, known);
        (_, span) = MediaRouting.FromWholeSeconds(span, Report(known, 2, t0.AddMilliseconds(542)));
        var (third, narrowed) = MediaRouting.FromWholeSeconds(span, Report(known, 3, t0.AddMilliseconds(756)));
        check("FromWholeSeconds starts at midpoint and narrows song start across reports",
            first.Position(t0) == TimeSpan.FromSeconds(2.5)
            && narrowed!.Earliest == t0.AddMilliseconds(-2458) && narrowed.Latest == t0.AddMilliseconds(-2244)
            && Math.Abs((third.Position(t0.AddSeconds(1)) - TimeSpan.FromSeconds(3.351)).TotalMilliseconds) < 1);

        var day = new DateTimeOffset(2026, 10, 26, 11, 53, 0, TimeSpan.Zero);
        (int Seconds, double At)[] reports = [(122, 31.301), (123, 31.844), (123, 32.125), (124, 32.665), (124, 33.212), (125, 33.737), (125, 34.272), (126, 34.811),
            (126, 35.352), (127, 35.629), (127, 36.169), (128, 36.712), (128, 37.240), (129, 37.786), (129, 38.324), (130, 38.870)];
        MediaRouting.WholeSecondStart? measured = null; MediaTrack estimate = known;
        foreach (var (seconds, at) in reports) (estimate, measured) = MediaRouting.FromWholeSeconds(measured, Report(known, seconds, day.AddSeconds(at)));
        var at124 = day.AddSeconds(32.352) + (day.AddSeconds(32.629) - day.AddSeconds(32.352)) / 2;
        check("Measured whole-second sequence narrows within 0.28s and resets on a seek",
            (measured!.Latest - measured.Earliest) <= TimeSpan.FromSeconds(0.28)
            && Math.Abs((estimate.Position(at124.AddSeconds(7)) - TimeSpan.FromSeconds(131)).TotalSeconds) < 0.15
            && MediaRouting.FromWholeSeconds(measured, Report(known, 10, day.AddSeconds(39))).Start is { } seek && seek.Latest - seek.Earliest == TimeSpan.FromSeconds(1));

        var tight = new MediaRouting.WholeSecondStart(known, day.AddSeconds(32.490), day.AddSeconds(32.510));
        var (earlyJitterTrack, earlyJitterSpan) = MediaRouting.FromWholeSeconds(tight, Report(known, 130, day.AddSeconds(162.450)));
        var (lateJitterTrack, lateJitterSpan) = MediaRouting.FromWholeSeconds(tight, Report(known, 130, day.AddSeconds(163.550)));
        check("Small whole-second jitter widens without half-second jump, while larger drift resets",
            earlyJitterSpan is not null && earlyJitterSpan.Latest - earlyJitterSpan.Earliest <= TimeSpan.FromMilliseconds(100)
            && Math.Abs((earlyJitterTrack.Position(day.AddSeconds(162.500)) - TimeSpan.FromSeconds(130.020)).TotalMilliseconds) < 20
            && lateJitterSpan is not null && lateJitterSpan.Latest - lateJitterSpan.Earliest <= TimeSpan.FromMilliseconds(100)
            && Math.Abs((lateJitterTrack.Position(day.AddSeconds(163.550)) - TimeSpan.FromSeconds(131.030)).TotalMilliseconds) < 20
            && MediaRouting.FromWholeSeconds(tight, Report(known, 130, day.AddSeconds(162.330))).Start is { } beyond && beyond.Latest - beyond.Earliest == TimeSpan.FromSeconds(1)
            && MediaRouting.FromWholeSeconds(tight, Report(known, 130, day.AddSeconds(163.670))).Start is { } after && after.Latest - after.Earliest == TimeSpan.FromSeconds(1));

        check("Paused, different-song, untimed, or fractional reports bypass whole-second smoothing",
            MediaRouting.FromWholeSeconds(measured, known with { State = MediaState.Paused }) is ({ } stopped, null) && stopped == known with { State = MediaState.Paused }
            && MediaRouting.FromWholeSeconds(measured, Report(known with { Title = "Other" }, 130, day.AddSeconds(39))).Start!.Latest - day.AddSeconds(39 - 130) == TimeSpan.Zero
            && MediaRouting.FromWholeSeconds(measured, known with { PositionKnown = false }).Start is null
            && MediaRouting.FromWholeSeconds(measured, known with { ReportedPosition = TimeSpan.FromSeconds(2.4) }).Start is null);

        // Audio session selection & silent capture recovery.
        MediaRouting.AudioSessionCandidate[] bothActive = [new(100, "AppleMusic", true), new(200, "AMPLibraryAgent", true)];
        check("PickAudioSession prefers sounding, then active, then known process, ignoring NaN peaks",
            MediaRouting.PickAudioSession(bothActive, "AMPLibraryAgent") == 200
            && MediaRouting.PickAudioSession([new(100, "AppleMusic", false), new(200, "AMPLibraryAgent", false), new(300, "Other", true)], "AMPLibraryAgent") == 300
            && MediaRouting.PickAudioSession([new(100, "AppleMusic", false), new(200, "AMPLibraryAgent", false)], "AMPLibraryAgent") == 200
            && MediaRouting.PickAudioSession([], "AMPLibraryAgent") is null
            && MediaRouting.PickAudioSession([new(200, "AMPLibraryAgent", true), new(100, "AppleMusic", true, 0.3f)], "AMPLibraryAgent") == 100
            && MediaRouting.PickAudioSession([new(200, "AMPLibraryAgent", true), new(100, "AppleMusic", true, float.NaN)], "AMPLibraryAgent") == 200);

        HashSet<uint> none = [], gave200 = [200];
        static bool Is(MediaRouting.SilentCaptureDecision d, MediaRouting.AudioCaptureAction action, uint? pid = null, bool unreadable = false) =>
            d.Action == action && d.ProcessId == pid && d.Unreadable == unreadable;
        check("EvaluateSilentCapture switches from silent to sounding process and stays put when nothing sounds",
            Is(MediaRouting.EvaluateSilentCapture([new(200, "AMPLibraryAgent", true), new(100, "AppleMusic", true, 0.3f)], 200, none, "AMPLibraryAgent"),
                MediaRouting.AudioCaptureAction.Switch, 100)
            && Is(MediaRouting.EvaluateSilentCapture([new(200, "AMPLibraryAgent", true), new(100, "AppleMusic", true, float.NaN)], 200, none, "AMPLibraryAgent"),
                MediaRouting.AudioCaptureAction.Keep));
        check("EvaluateSilentCapture falls back to peak for unreadable sessions and skips previously unreadable processes",
            Is(MediaRouting.EvaluateSilentCapture([new(200, "AMPLibraryAgent", true, 0.3f), new(100, "AppleMusic", true)], 200, none, "AMPLibraryAgent"),
                MediaRouting.AudioCaptureAction.FallbackToPeak, unreadable: true)
            && Is(MediaRouting.EvaluateSilentCapture([new(100, "AppleMusic", true, 0.3f), new(200, "AMPLibraryAgent", true, 0.3f)], 100, gave200, "AMPLibraryAgent"),
                MediaRouting.AudioCaptureAction.FallbackToPeak, unreadable: true)
            && Is(MediaRouting.EvaluateSilentCapture([new(100, "AppleMusic", true), new(300, "AMPLibraryAgent", true, 0.3f)], null, none, "AMPLibraryAgent"),
                MediaRouting.AudioCaptureAction.Switch, 300)
            && Is(MediaRouting.EvaluateSilentCapture([new(200, "AMPLibraryAgent", true, 0.3f)], null, gave200, "AMPLibraryAgent"),
                MediaRouting.AudioCaptureAction.Keep));

        string loop = AppleMusicRepeat.RepeatGlyph, one = AppleMusicRepeat.RepeatOneGlyph;
        var traditional = new AppleMusicRepeat();
        var english = new AppleMusicRepeat();
        bool unknownFirst = english.Observe(loop, "Repeat Off") is null;
        english.Observe(loop, "Repeat All"); english.Observe(one, "Repeat One");
        check("AppleMusicRepeat recognizes known localized names and learns unknown languages from the cycle",
            traditional.Observe(loop, "不要重複") == MediaRepeat.None && traditional.Observe(loop, "全部重複") == MediaRepeat.List
            && traditional.Observe(one, "重複單首歌曲") == MediaRepeat.Track && traditional.Observe("?", "x") is null
            && unknownFirst && english.Observe(loop, "Repeat Off") == MediaRepeat.None && english.Observe(loop, "Repeat All") == MediaRepeat.List);

        var paused = known with { State = MediaState.Paused, ReportedPosition = TimeSpan.FromSeconds(1), PositionAt = t0.AddMilliseconds(80) };
        check("SettlingAfterSeek suppresses only a transient pause immediately after a seek on the same playing song",
            MediaRouting.SettlingAfterSeek(known, paused, t0, t0.AddMilliseconds(100))
            && !MediaRouting.SettlingAfterSeek(known, paused, t0, t0 + MediaRouting.SeekSettle)
            && !MediaRouting.SettlingAfterSeek(known, paused, null, t0)
            && !MediaRouting.SettlingAfterSeek(known, paused with { Title = "Other" }, t0, t0.AddMilliseconds(100))
            && !MediaRouting.SettlingAfterSeek(known with { State = MediaState.Paused }, paused, t0, t0.AddMilliseconds(100)));
    }
}
