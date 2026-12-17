using BrimDeck.Core;

internal static class MediaPlaybackStackTests
{
    public static void Run(Action<string, bool> check)
    {
        var t0 = new DateTimeOffset(2026, 9, 23, 0, 0, 0, TimeSpan.Zero);
        static MediaTrack T(string id, MediaState state, string? source = null) => new() { Id = id, Source = source ?? id, State = state };
        const MediaState P = MediaState.Playing, S = MediaState.Paused;

        var stack = new MediaPlaybackStack();
        bool single = stack.Update([T("A", P)], t0).Current == "A";
        var b = stack.Update([T("A", P), T("B", P)], t0.AddSeconds(10));
        var bPaused = stack.Update([T("A", P), T("B", S)], t0.AddSeconds(20));
        bool afterGrace = stack.Update([T("A", P), T("B", S)], t0.AddSeconds(24)).Current == "A";
        check("Stack elevates newer playing source, holds briefly on pause, then returns to earlier playing source",
            single && b.Current == "B" && b.Started == "B"
            && bPaused.Current == "B" && bPaused.RecheckAt == t0.AddSeconds(20) + MediaPlaybackStack.Grace && afterGrace);

        var c = stack.Update([T("A", P), T("B", S), T("C", P)], t0.AddSeconds(30));
        stack.Update([T("A", S), T("B", S), T("C", P)], t0.AddSeconds(40));
        bool lowerStop = stack.Update([T("A", S), T("B", S), T("C", P)], t0.AddSeconds(50)).Current == "C";
        bool resumeOlder = stack.Update([T("A", P), T("B", S), T("C", P)], t0.AddSeconds(60)).Current == "A";
        check("Stack puts new/resumed sources on top and ignores lower pauses", c.Current == "C" && c.Started == "C" && lowerStop && resumeOlder);

        var closed = new MediaPlaybackStack();
        closed.Update([T("A", P)], t0); closed.Update([T("A", P), T("B", P)], t0.AddSeconds(1));
        var idle = new MediaPlaybackStack();
        idle.Update([T("A", P)], t0); idle.Update([T("A", P), T("B", P)], t0.AddSeconds(1));
        idle.Update([T("A", P), T("B", S)], t0.AddSeconds(2));
        idle.Update([T("A", S), T("B", S)], t0.AddSeconds(10));
        check("Closing top switches immediately; idle retains previous source and ignores newly appearing paused sources",
            closed.Update([T("A", P)], t0.AddSeconds(2)).Current == "A"
            && idle.Update([T("A", S), T("B", S)], t0.AddSeconds(20), previous: "A").Current == "A"
            && idle.Update([T("A", P), T("B", S), T("D", S)], t0.AddSeconds(30)).Current == "A");

        var gap = new MediaPlaybackStack();
        gap.Update([T("A", P)], t0); gap.Update([T("A", P), T("B", P)], t0.AddSeconds(1));
        gap.Update([T("A", MediaState.Unknown), T("B", P)], t0.AddSeconds(100));
        var songChange = gap.Update([T("A", P), T("B", P)], t0.AddSeconds(101));
        gap.Update([T("A", P), T("B", MediaState.Unknown)], t0.AddSeconds(200));
        check("Transient Unknown state during song change neither promotes an older player nor demotes the top one",
            songChange.Current == "B" && songChange.Started is null
            && gap.Update([T("A", P), T("B", MediaState.Unknown)], t0.AddSeconds(201)).Current == "B");

        var startup = new MediaPlaybackStack();
        var renamed = new MediaPlaybackStack();
        renamed.Update([T("qq:1", P, "QQ 音乐")], t0); renamed.Update([T("qq:1", P, "QQ 音乐"), T("B", P)], t0.AddSeconds(1));
        var fallback = renamed.Update([T("system:q", P, "QQ 音乐"), T("B", P)], t0.AddSeconds(2));
        check("Startup prefers Windows current session and renamed routes preserve stack order",
            startup.Update([T("A", P), T("B", P), T("C", P)], t0, systemCurrent: "B").Current == "B"
            && fallback.Current == "B" && fallback.Started is null);

        MediaTrack[] before = [T("qq:1", P, "QQ 音乐"), T("B", P)];
        check("FollowPin stays on present source, follows renamed route, releases on close, and never steals an existing player",
            MediaPlaybackStack.FollowPin("qq:1", "QQ 音乐", before, before) == "qq:1"
            && MediaPlaybackStack.FollowPin("qq:1", "QQ 音乐", [T("system:q", S, "QQ 音乐"), T("B", P)], before) == "system:q"
            && MediaPlaybackStack.FollowPin("qq:1", "QQ 音乐", [T("B", P)], before) is null
            && MediaPlaybackStack.FollowPin("qq:1", "QQ 音乐", [T("B", P, "QQ 音乐")], before) is null);

        var handover = new MediaSessionHandover();
        handover.Depart("system:a", "Chrome", t0);
        bool sameClaims = handover.Claim("chrome", t0.AddSeconds(0.5)) == "system:a" && !handover.Holds("system:a", t0.AddSeconds(0.5));
        handover.Depart("system:a", "Chrome", t0);
        bool otherBlocked = handover.Claim("cloudmusic.exe", t0.AddSeconds(0.5)) is null && handover.Holds("system:a", t0.AddSeconds(0.5));
        bool expires = !handover.Holds("system:a", t0 + MediaSessionHandover.Hold) && handover.Claim("Chrome", t0 + MediaSessionHandover.Hold) is null && handover.NextExpiry is null;
        check("MediaSessionHandover transfers departed route to same app only and expires after Hold", sameClaims && otherBlocked && expires);

        var skip = new MediaPlaybackStack();
        skip.Update([T("netease", S), T("chrome", P)], t0);
        bool held = skip.Update([T("netease", S), T("chrome", S)], t0.AddSeconds(1)).Current == "chrome";
        var continued = skip.Update([T("netease", S), T("chrome", P)], t0.AddSeconds(1.2));
        check("Held browser route between songs keeps panel focus and continues without counting as a new start",
            held && continued.Current == "chrome" && continued.Started is null);

        var gate = new TrackNoticeGate();
        static MediaTrack Song(MediaState state, bool log = false) => new() { Title = "Song", State = state, IsNeteaseLog = log };
        gate.Arm(t0);
        bool immediate = gate.Observe(Song(P), t0.AddMilliseconds(100)) && !gate.Armed;
        gate.Arm(t0); gate.Observe(Song(MediaState.Stopped), t0.AddSeconds(0.1));
        bool afterBriefStop = gate.Observe(Song(P), t0.AddSeconds(1.5));
        gate.Arm(t0); gate.Disarm();
        bool disarmed = !gate.Observe(Song(P), t0.AddSeconds(0.1));
        check("TrackNoticeGate shows on immediate play or brief stop and stays quiet when disarmed", immediate && afterBriefStop && disarmed);

        gate.Arm(t0);
        bool logWait = !gate.Observe(Song(MediaState.Unknown, true), t0.AddMilliseconds(100)) && gate.Observe(Song(P, true), t0.AddSeconds(5.3));
        gate.Arm(t0);
        bool manualLate = !gate.Observe(Song(S), t0.AddSeconds(1)) && !gate.Observe(Song(P), t0.AddSeconds(6)) && !gate.Armed;
        check("TrackNoticeGate keeps NetEase log armed until state is known and expires manual late starts", logWait && manualLate);

        // Chrome's one session briefly carries another tab's media while the playing tab changes songs.
        MediaTrack Clip(string title, MediaState state, double at, double length = 200) => new()
        { Id = "system:c", Title = title, Artist = title + " artist", State = state, PositionKnown = true, End = TimeSpan.FromSeconds(length), ReportedPosition = TimeSpan.FromSeconds(at), PositionAt = t0 };
        var swap = new MediaSwapGuard();
        var playing = Clip("Die With A Smile", P, 120);
        check("MediaSwapGuard holds paused, mid-stream, and empty interim tabs while a song plays",
            swap.Holds(playing, Clip("Antigravity Dashboard", S, 9, 40), t0) && swap.RecheckAt == t0 + MediaSwapGuard.Hold
            && swap.Holds(playing, Clip("Antigravity Dashboard", P, 9, 40), t0.AddSeconds(0.2))
            && swap.Holds(playing, Clip("", MediaState.Unknown, 0, 0) with { PositionKnown = false }, t0.AddSeconds(0.3)));
        check("MediaSwapGuard passes through next song from start, same-song pause, and paused source switches",
            !swap.Holds(playing, Clip("Espresso", P, 0.2), t0.AddSeconds(0.4)) && swap.RecheckAt is null
            && !new MediaSwapGuard().Holds(playing, playing with { State = S }, t0)
            && !new MediaSwapGuard().Holds(playing with { State = S }, Clip("Antigravity Dashboard", S, 9, 40), t0));
        var real = new MediaSwapGuard();
        real.Holds(playing, Clip("Other tab", S, 30), t0);
        check("MediaSwapGuard shows a lasting tab switch once the hold ends",
            real.Holds(playing, Clip("Other tab", S, 30), t0.AddSeconds(1)) && !real.Holds(playing, Clip("Other tab", S, 30), t0 + MediaSwapGuard.Hold) && real.RecheckAt is null);

        // MusicTimelineHold keeps progress-bar space while the next song's timeline is pending.
        var timeline = new MusicTimelineHold();
        var next = Clip("Espresso", P, 0) with { PositionKnown = false };
        timeline.Observe(playing, t0); timeline.Observe(next, t0.AddSeconds(0.1));
        bool shortHold = timeline.Holds(t0.AddSeconds(0.5)) && timeline.Until == t0.AddSeconds(0.1) + MusicTimelineHold.Hold
            && !timeline.Holds(t0.AddSeconds(0.1) + MusicTimelineHold.Hold);
        timeline.Observe(playing, t0); timeline.Observe(next with { TimelinePending = true }, t0.AddSeconds(0.1));
        bool pendingLong = timeline.Holds(t0.AddSeconds(5));
        timeline.Observe(next, t0.AddSeconds(5));
        bool shortened = timeline.Until == t0.AddSeconds(5) + MusicTimelineHold.Hold;
        timeline.Observe(Clip("Espresso", P, 0.5), t0.AddSeconds(5.5));
        check("MusicTimelineHold waits briefly, extends while pending, and ends when timeline arrives",
            shortHold && pendingLong && shortened && !timeline.Holds(t0.AddSeconds(5.5)) && timeline.Until is null);

        timeline.Observe(playing, t0); timeline.Observe(next with { Id = "system:other" }, t0.AddSeconds(0.1));
        var never = new MusicTimelineHold();
        never.Observe(next, t0); never.Observe(next with { Title = "Other" }, t0.AddSeconds(1));
        check("MusicTimelineHold does not hold for a different player or one that never had a timeline",
            !timeline.Holds(t0.AddSeconds(0.1)) && !never.Holds(t0.AddSeconds(1)));
    }
}
