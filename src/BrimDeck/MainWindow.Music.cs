using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using BrimDeck.Core;
using BrimDeck.Native;
using MediaState = BrimDeck.Core.MediaState;

namespace BrimDeck;

public partial class MainWindow
{
    internal static readonly DependencyProperty SuppressToolTipsProperty = DependencyProperty.RegisterAttached(
        "SuppressToolTips", typeof(bool), typeof(MainWindow), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.Inherits));
    static MainWindow()
    {
        // ToolTipOpening is a direct event. A class handler covers nested template elements as well as their controls.
        static void Suppress(object sender, ToolTipEventArgs e)
        {
            if (sender is DependencyObject element && (bool)element.GetValue(SuppressToolTipsProperty)) e.Handled = true;
        }
        EventManager.RegisterClassHandler(typeof(FrameworkElement), ToolTipService.ToolTipOpeningEvent, new ToolTipEventHandler(Suppress), true);
        EventManager.RegisterClassHandler(typeof(FrameworkContentElement), ToolTipService.ToolTipOpeningEvent, new ToolTipEventHandler(Suppress), true);
    }
    private double _pageWidth = 760, _widestPage = 760;
    private MediaSessions? _media => _app.Media;
    private MediaTrack? _mediaTrack;
    private IReadOnlyList<MediaTrack> _mediaTracks = [];
    private IEnumerable<MediaTrack> SourcesInMenuOrder => _mediaTracks.OrderBy(track => track.Source == "Cloudy");
    private string? _pinnedMedia;
    private BitmapSource? _mediaCover;
    private Brush _musicAccent = MusicVisuals.Accent(null);
    // The color the cover gave, if it gave one; _musicAccent is the theme's equalizer color otherwise.
    private Color? _coverAccent;
    // Soft atmosphere tint from the cover (MusicVisuals.CoverGlow); null without a usable sample.
    private Color? _coverGlow;
    private Lyrics _lyrics = Lyrics.Empty;
    // The track _lyrics were found for.
    private MediaTrack? _lyricsTrack;
    private MusicLyricsState _lyricsState = MusicLyricsState.None;
    private CancellationTokenSource? _lyricsRequest;
    // Completed when Apple Music or KuGou writes a lyric file while the current song has none of its player's own.
    private TaskCompletionSource? _localLyricsWritten;
    private string _lyricsKey = "", _musicRenderKey = "", _compactLyric = "";
    // Drives the equalizer, which must keep moving while the cursor moves; see PromptTimer.
    private PromptTimer _musicTick = null!;
    private DateTimeOffset _lastMusicTick = DateTimeOffset.UtcNow, _positionTick;
    private readonly TrackNoticeGate _trackNotice = new();
    private bool _musicStarted, _musicStale, _seeking, _updatingSeek, _commandBusy;
    private MediaSessions? _audioEventMedia;
    private int _lastElapsedSec = -1, _lastDurationSec = -1;
    private double _compactTextSlot, _karaokeFrameAt;
    private (bool Ready, double Scale, bool Media, int SteadyRings, double FixedFace, double StripWidth, double Dpi, bool Equalizer, int Bars, bool ShowCover, double RingDiameter, double RingsWidth, double SteadyWanted, bool HasQuotaStrip) _compactFollowSpec;
    private MediaTrack? _seekTrack;
    private readonly MediaSeekPreview _seekPreview = new();
    // The time under the pointer while it rests on the progress bar: the lyrics show the line that time falls in, as a look
    // at the song, and go back to the line playing when it leaves. The seconds are the bar's own (inside a QQ preview's clip),
    // and Lyrics shifts them into the song, so the look and the line playing read the same frame. The index is the line the
    // time last fell in, so a move within one line does not lay the lyrics out again.
    private double? _seekPreviewAt;
    private int _seekPreviewIndex = -1;
    // A seek that was just let go while the pointer still rests on the bar: the song plays from there and the lyrics follow it,
    // until the pointer moves along the bar again, which is a deliberate look at other lines.
    private bool _seekPreviewMuted;
    private double _seekPreviewMutedX;
    // The collapsed lyric and the page's lines share one hold, so they never show different lines (LyricHold).
    private readonly LyricHold _lyricHold = new();
    // Whether the collapsed row is showing a word-timed lyric, so the frame loop knows whose sweep to drive.
    private bool _karaokeCompact;
    // Whether the sweep's frames run at the open page's rate rather than the collapsed row's (KaraokeFrame).
    private bool _karaokePage;
    // The words of the line the lyric areas show, as the last position update gave them: a frame that finds other words knows
    // the next line has started (KaraokeFrame).
    private IReadOnlyList<LyricWord>? _karaokeWords;
    // Keeps the progress bar's room while the player moves to its next song; the timer lays the page out again when it ends.
    private readonly MusicTimelineHold _timelineHold = new();
    private DispatcherTimer? _timelineHoldEnd, _albumWaitTimer, _lyricsWaitTimer;
    private Slider? _musicSeek;
    private readonly ScaleTransform _musicCoverScale = new(1, 1);
    private TextBlock? _musicElapsed, _musicDuration, _lyricNext, _musicMessage;
    private MusicMarquee? _musicTitle, _lyricCurrent;
    // Without the cover the lyrics column shows more lines around the current one (MusicLayout.Columns).
    private Grid? _musicInfo;
    private Canvas? _musicControls;
    private Button? _musicFullControl;
    private TextBlock? _musicSmtcHint;
    // The players installed on this PC, listed while nothing plays (MusicLauncher); null until the first detection ends.
    private IReadOnlyList<MusicPlayerTarget>? _musicLaunchers;
    private bool _musicLaunchersLoading;
    private TextBlock? _musicLauncherNote;
    private readonly Dictionary<MediaCommand, (MusicControlButton Button, string Icon)> _musicControlButtons = new();
    // The transport button the pointer last clicked, and when (Environment.TickCount64): only its own new glyph grows into place
    // (motion-review F10, GlyphGrowth).
    private (MediaCommand Id, long At)? _musicPointerClick;
    // The player's own volume: the speaker at the right end of the transport row, the wheel over it, and the lever resting on
    // it opens.
    private MusicControlButton? _musicVolume;
    private float? _volumeLevel;
    private string _volumeIconKey = "";
    private double _volumeSize;
    private PanelLook _volumeLook = PanelTheme.Main;
    private Popup? _volumePopup;
    // The look, accent and theme the open lever was built with: one built for another is built again rather than kept.
    private (PanelLook Look, Brush Accent, long Generation) _volumeLeverBuilt;
    private Canvas? _volumeLever;
    private Border? _volumeFill;
    private System.Windows.Shapes.Ellipse? _volumeKnob;
    private BrowserLabel? _volumeText;
    // The lever's own hold on the player's sessions while it is dragged, so a move does not enumerate them again.
    private IVolumeLevel? _volumeHandle;
    // Hears the player's sessions change their volume, and whether they are muted.
    private PlayerVolume? _volumeWatch;
    // Waits for the first session of a player that has none yet (PlayerVolume.HasSessions), in place of _volumeWatch.
    private PlayerVolume? _volumeWait;
    // The player _volumeWatch or _volumeWait is for: another player (or none) replacing it lets the watch go (MediaChanged).
    private MediaAppOwner? _volumeOwner;
    private bool _volumeMuted;
    // When a session was last looked for, apart from when the level was last read: a notice updates the latter, and would
    // otherwise hold off looking again.
    private long _volumeOpenAt;
    // The lever's own pieces, so its arrow can turn around when the button sits too near the screen's top.
    private bool _volumeLeverBelow;
    private System.Windows.Shapes.Path? _volumeArrow;
    private Border? _volumeBubble;
    private StackPanel? _volumeStack;
    // While the lever is under the pointer, the session's own notices must not read the level back over what the pointer writes.
    private bool _volumeDragging;
    private long _volumeIgnoreUntil;
    // A write is confirmed by reading the player back after the suppression window: setters swallow failures, and a notice
    // lost to that window would leave the speaker showing a level that never took. One timer merges a burst of writes.
    private DispatcherTimer? _volumeReadBack;
    private const double VolumeTrackHeight = 96, VolumeKnobSize = 12;
    private MusicEqualizer? _musicEqualizer, _compactEqualizer;
    private readonly double[] _flowLevels = new double[CompactMusicLayout.MaximumBars];
    private MusicMarquee? _compactMarquee;
    // The collapsed title that has scrolled its laps (MusicMarquee.Laps): a row built again for it keeps it resting, until the
    // text changes or the pointer comes over the island.
    private string? _compactTitleRested;
    private ClockFace? _compactClock;
    private GlideCarousel? _quotaCarousel;
    private TimeSpan _quotaElapsed;
    // The readings' carousel while they are wider than their region, and its place in the cycle across rebuilds.
    private ReadingsCarousel? _stripCarousel;
    private TimeSpan _stripElapsed;

    private void InitializeMusic()
    {
        _page = Settings.LastPage;
        _sourceMenuWatch = new(Dispatcher, TickSourceMenu) { Interval = TimeSpan.FromMilliseconds(40) };
        // Four times a second for the position; the bars move on the row clock instead (MusicFrame).
        _musicTick = new(Dispatcher, TickMusic) { Interval = TimeSpan.FromMilliseconds(250) };
        HoverZone.IsVisibleChanged += (_, _) => { UpdateMusicTimer(); UpdateVisibleClocks(); };
        _app.MediaChanged += MediaChanged;
        _app.Lyrics.AppleLyricsWritten += LocalLyricsWritten; _app.Lyrics.KugouLyricsWritten += LocalLyricsWritten;
        DisplayPower.Changed += DisplayPowerChanged;
    }
    private void StartMusic()
    {
        _musicStarted = true;
        ApplyMusicSettings();
        // A panel opened while music plays takes the current song without announcing it as a new one.
        if (_media is { } media) { _pinnedMedia = media.Pinned; ApplyMediaUpdate(media.Current, media.Tracks, media.Cover, notice: false); }
    }
    private void ApplyMusicSettings()
    {
        if (!Settings.MusicPage) CloseSourceMenu();
        _page = CurrentPage;
        if (!Settings.UsagePage || !IsUsagePage) _details = false;
        if (_musicStarted) _app.StartMedia();
        SyncAudioEventSubscription();
        if (!Settings.MediaWanted) { _mediaTrack = null; _mediaCover = null; _mediaTracks = []; _seekPreview.Observe(null, DateTimeOffset.UtcNow); _coverFadeUnder = null; }
        UpdateLyrics();
        SyncMusicWash();
    }
    private void SyncAudioEventSubscription()
    {
        var current = _media;
        if (ReferenceEquals(_audioEventMedia, current)) return;
        if (_audioEventMedia is not null) _audioEventMedia.AudioResumed -= OnAudioResumed;
        _audioEventMedia = current;
        if (current is not null) current.AudioResumed += OnAudioResumed;
    }
    private void OnAudioResumed() => UpdateMusicTimer();
    internal void ReleaseMusicPageState()
    {
        _albumWaitTimer?.Stop(); _albumWaitTimer = null;
        _lyricsWaitTimer?.Stop(); _lyricsWaitTimer = null;
        _timelineHoldEnd?.Stop(); _timelineHoldEnd = null;
        _coverFadeUnder = null; _coverFadeAt = 0; _musicCoverShown = null; _musicSong = null;
        _lastElapsedSec = _lastDurationSec = -1;
        _musicStale = true;
        ReleaseVolume();
    }
    private void MediaChanged()
    {
        if (_media is null) return;
        _pinnedMedia = _media.Pinned;
        // Another player took the place of the one being followed, or none is left: the watch holds that player's sessions, so
        // it is let go here and looked up again for the current one when the page renders. Another song in the same player
        // keeps the watch, as its sessions are the same.
        // The speaker and its lever hold sessions of the player that was followed when they opened. A different player now
        // playing makes those sessions stale: let go of the whole volume hold, including a drag in progress, so the next
        // render binds the new one. A new song in the same player keeps them.
        if (_volumeOwner != _media.CurrentOwner) ReleaseVolume();
        ApplyMediaUpdate(_media.Current, _media.Tracks, _media.Cover);
    }
    private void ApplyMediaUpdate(MediaTrack? track, IReadOnlyList<MediaTrack> tracks, BitmapSource? cover, bool notice = true)
    {
        bool changedSong = _mediaTrack?.Id != track?.Id || _mediaTrack is not null && track is not null && !SameMediaSong(_mediaTrack, track);
        bool lyricsChanged = changedSong || _mediaTrack?.SongKey != track?.SongKey || _mediaTrack?.SongId != track?.SongId || _mediaTrack?.EmbeddedLyrics != track?.EmbeddedLyrics;
        var old = _mediaTrack;
        _mediaTrack = track; _mediaTracks = tracks;
        var now = DateTimeOffset.UtcNow;
        _seekPreview.Observe(track, now);
        _timelineHold.Observe(track, now); ScheduleTimelineHoldEnd(now);
        bool coverChanged = _mediaCover != cover;
        if (coverChanged)
        {
            _mediaCover = cover;
            _musicAccent = MusicVisuals.Accent(_mediaCover, out _coverAccent, out _coverGlow, Look);
        }
        // A new song scrolls its title again, even one of the same name.
        if (changedSong) _compactTitleRested = null;
        if (changedSong)
        {
            _seeking = false; _seekTrack = null;
            _albumExpected = track is not null && old?.Id == track.Id && (old.Album.Length > 0 || _albumExpected);
            _songChangedAt = now; ScheduleMusicWait(ref _albumWaitTimer, AlbumWait); ScheduleMusicWait(ref _lyricsWaitTimer, LyricsWait);
            // A notice still on screen switches to the new title instead of giving way to the summary until playback starts.
            if (_mediaTrack is not null && Settings.MusicTrackNotice && notice) _trackNotice.Arm(now); else _trackNotice.Disarm();
        }
        // The coordinator lets the title show on the island only when nothing more important does (NoticeCenter.TryTrack). A song
        // whose title has not come yet keeps the gate armed until it does.
        if (_mediaTrack is { Title.Length: > 0 } && _trackNotice.Observe(_mediaTrack, now)) _app.Notices.TryTrack(this);
        if (lyricsChanged) UpdateLyrics();
        if (changedSong || lyricsChanged || coverChanged || old?.State != _mediaTrack?.State || old?.HasTimeline != _mediaTrack?.HasTimeline) RenderCompact();
        if (IsMusicPage) RenderMusic();
        else if (changedSong || coverChanged) SyncMusicWash();
        // Native lyric events must update compact text even while playback is paused.
        UpdateMusicPosition();
        UpdateMusicTimer();
    }
    // When the song on screen changed: its timed lyrics wait for its timeline only for a while (LyricsAwaitTimeline), and the
    // column layout keeps the album's line only for a while (AlbumPending).
    private DateTimeOffset _songChangedAt;
    private static readonly TimeSpan LyricsWait = MusicTimelineHold.PendingHold, AlbumWait = TimeSpan.FromSeconds(3);
    // The player named the album of its previous song: the new song's album, missing at first, is likely on its way. NetEase's
    // session leads a skip without one, and the log brings it a moment later (MediaRouting.PreferSystem). A player that names
    // no album keeps nothing for it.
    private bool _albumExpected;
    // The column layout keeps the album's line, empty, while the album is on its way, rather than laying the titles out without
    // it and moving them when it comes. An album that has not come within AlbumWait is not waited for any longer.
    private bool AlbumPending(MediaTrack track) => _albumExpected && track.Album.Length == 0 && DateTimeOffset.UtcNow - _songChangedAt < AlbumWait;
    // No update reports that a wait is over, so the page is laid out again then: with the lyrics whole if the timeline never
    // came, without the album's line if the album never came. Reuses one timer per wait instead of allocating per song skip.
    private void ScheduleMusicWait(ref DispatcherTimer? slot, TimeSpan delay)
    {
        slot?.Stop();
        if (slot is null)
        {
            var timer = slot = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher);
            timer.Tick += (_, _) => { timer.Stop(); if (IsMusicPage) RenderMusic(); };
        }
        slot.Interval = delay + TimeSpan.FromMilliseconds(50);
        slot.Start();
    }
    private void ScheduleTimelineHoldEnd(DateTimeOffset now)
    {
        _timelineHoldEnd?.Stop();
        if (_timelineHold.Until is not { } until || until <= now) return;
        if (_timelineHoldEnd is null)
        {
            var timer = _timelineHoldEnd = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher);
            timer.Tick += (_, _) => { timer.Stop(); if (IsMusicPage) RenderMusic(); };
        }
        // A little after the end, so the page laid out then no longer holds.
        _timelineHoldEnd.Interval = until - now + TimeSpan.FromMilliseconds(50); _timelineHoldEnd.Start();
    }
    // The expanded page and the compact text choose lyrics independently; either one is enough to look them up.
    private bool CompactLyrics => (Settings.ShowsMusic(Settings.Style) || Settings.IslandFromIndicator is { } island && Settings.ShowsMusic(island)) && Settings.MusicText == CompactMusicText.Lyrics;
    private bool NeedsLyrics => Settings.MusicPage && Settings.LyricsEnabled || CompactLyrics;
    // While the song is paused the collapsed title or lyric, the cover, or both give way (DeckSettings.MusicPausedHide); the state
    // change builds the row again.
    private bool PausedHides(PausedMusicHide part) => _mediaTrack?.State == MediaState.Paused && (Settings.MusicPausedHide == part || Settings.MusicPausedHide == PausedMusicHide.Both);
    private string LyricsKey(MediaTrack? track) => NeedsLyrics && track is not null
        ? string.Join("\n", track.Id, track.SongKey, track.SongId, track.EmbeddedLyrics) : "";
    private async void UpdateLyrics()
    {
        string key = LyricsKey(_mediaTrack);
        if (_lyricsKey == key) return;
        var requested = _mediaTrack;
        // NetEase's song/detail can fill a blank artist or album after the song's lyrics are shown (MediaRouting.FillDetails):
        // the lyrics found stay, and are not looked up again.
        if (key.Length > 0 && requested is not null && _lyricsTrack is { } known && (_lyrics.Lines.Count > 0 || _lyrics.Instrumental)
            && MediaRouting.OnlyDetailsFilled(known, requested))
        { _lyricsKey = key; _lyricsTrack = requested; return; }
        _lyricsKey = key; _lyricsRequest?.Cancel(); _lyricsRequest?.Dispose(); _lyricsRequest = null;
        // A player announces a song in a few updates (its title, then its length or its song ID), each of which looks the lyrics
        // up again. Lyrics found for the same song stay shown until the next ones are found: cleared, the lyrics of KuGou's own
        // file, found at once, went and came back.
        bool songChanged = key.Length == 0 || requested is null || _lyricsTrack is not { } shown || shown.Id != requested.Id || !SameMediaSong(shown, requested);
        if (songChanged)
        { _lyrics = Lyrics.Empty; _lyricsTrack = null; _compactLyric = ""; _musicRenderKey = ""; }
        if (key.Length == 0 || requested is null) { SetLyricsState(MusicLyricsState.None); return; }
        if (!requested.IsQqMusic && !string.IsNullOrWhiteSpace(requested.EmbeddedLyrics))
        { ShowLyrics(Lyrics.Parse(requested.EmbeddedLyrics, null, requested.Duration.TotalSeconds, requested.Source), requested); return; }
        SetLyricsState(MusicLyricsState.Loading);
        var request = CancellationTokenSource.CreateLinkedTokenSource(_app.Lifetime.Token); _lyricsRequest = request;
        // Apple Music and KuGou write a song's lyrics as the song starts, which can be after the song changes here, or later
        // still: until the player's own are found they are looked for again 3 and 15 seconds later and whenever the player
        // writes a lyric file, keeping any lyrics already shown.
        bool waitLocal = requested.IsAppleMusic || requested.IsKugou;
        for (int attempt = 0; ; attempt++)
        {
            Lyrics lyrics;
            try { lyrics = await _app.Lyrics.FindAsync(requested, true, request.Token); }
            catch (OperationCanceledException) { return; }
            catch (Exception)
            {
                // A hard failure after providers were asked: the area says unavailable, not a blank slot.
                if (_lyricsKey == key) SetLyricsState(MusicLyricsState.Unavailable);
                return;
            }
            if (request.IsCancellationRequested || _lyricsKey != key) return;
            bool hit = lyrics.Lines.Count > 0 || lyrics.Instrumental;
            bool own = requested.IsAppleMusic ? lyrics.Source == LyricsService.AppleSource
                : !requested.IsKugou || lyrics.Source == LyricsService.KugouLocalSource;
            if (hit) ShowLyrics(lyrics, requested);
            else if (lyrics.Offline)
            {
                // No lyrics site could be reached: the area says the PC is offline, and the lookup is tried again every 10
                // seconds, so the lyrics come once it is online again. The player's own lyric file is looked for each time too.
                ShowLyrics(lyrics, requested);
                try { await (waitLocal ? Task.WhenAny(OfflineRetry(request.Token), (_localLyricsWritten = new(TaskCreationOptions.RunContinuationsAsynchronously)).Task) : OfflineRetry(request.Token)); }
                catch (OperationCanceledException) { return; }
                if (request.IsCancellationRequested || _lyricsKey != key) return;
                attempt--;
                continue;
            }
            else if (!waitLocal || own) { ShowLyrics(lyrics, requested); break; }
            // After the last timed retry the area says there are none, but a lyric file the player writes later still shows.
            else if (attempt >= 2) ShowLyrics(lyrics, requested);
            if (hit && own) break;
            try
            {
                var written = (_localLyricsWritten = new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
                await (attempt < 2 ? Task.WhenAny(written, Task.Delay(TimeSpan.FromSeconds(attempt == 0 ? 3 : 15), request.Token)) : written.WaitAsync(request.Token));
                request.Token.ThrowIfCancellationRequested();
                // The file is read once Apple Music has finished writing it.
                if (written.IsCompleted) await Task.Delay(TimeSpan.FromSeconds(1), request.Token);
            }
            catch (OperationCanceledException) { return; }
        }
    }
    // Timed lyrics in place of timed lyrics (found again, or the player's own in place of a provider's) change only the lines
    // shown, as the song plays; the page and the collapsed row are built again only when the lyrics take another form.
    private void ShowLyrics(Lyrics lyrics, MediaTrack track)
    {
        var state = lyrics.Lines.Count > 0 || lyrics.Instrumental ? MusicLyricsState.Ready : lyrics.Offline ? MusicLyricsState.Offline : MusicLyricsState.None;
        bool sameForm = ReferenceEquals(lyrics, _lyrics) || LyricsForm(lyrics).Equals(LyricsForm(_lyrics)) && lyrics.Synced && lyrics.Lines.Count > 0
            || Bare(lyrics) && Bare(_lyrics);
        // No lyrics, whichever lookup found none (a retry while offline finds none again every 10 seconds).
        static bool Bare(Lyrics l) => l.Lines.Count == 0 && !l.Instrumental;
        bool sameState = _lyricsState == state;
        _lyrics = lyrics; _lyricsTrack = track; _lyricsState = state;
        if (sameForm && sameState) { UpdateMusicPosition(); return; }
        _musicRenderKey = "";
        if (IsMusicPage) RenderMusic();
        if (CompactLyrics) RenderCompact();
    }
    private static Task OfflineRetry(CancellationToken token) => Task.Delay(TimeSpan.FromSeconds(10), token);
    private void SetLyricsState(MusicLyricsState state)
    {
        if (_lyricsState == state) return;
        _lyricsState = state;
        _musicRenderKey = "";
        if (IsMusicPage) RenderMusic();
        if (CompactLyrics) RenderCompact();
    }
    // Shown in the lyric area while lyrics are enabled and there is nothing to sing along to yet.
    private string LyricsStatusLabel => _lyricsState switch
    {
        MusicLyricsState.Loading => Loc.T("正在加载歌词…", "Loading lyrics…"),
        MusicLyricsState.None => Loc.T("暂无歌词", "No lyrics"),
        MusicLyricsState.Unavailable => Loc.T("无法获取歌词", "Lyrics unavailable"),
        MusicLyricsState.Offline => Loc.T("未联网，无法获取歌词", "No internet connection for lyrics"),
        _ => ""
    };
    // What of the lyrics the page is built from (RenderMusic): timed lyrics fill its lines as the song plays, so other timed
    // lyrics build no new page; untimed lyrics are shown whole.
    private static object LyricsForm(Lyrics lyrics) => lyrics.Synced && lyrics.Lines.Count > 0 ? "timed" : lyrics;
    private void LocalLyricsWritten() => Dispatcher.BeginInvoke(() => _localLyricsWritten?.TrySetResult());
    private void ToggleSourcePin(ContextMenu menu, MenuItem item, string id)
    {
        bool pin = !Equals(item.Tag, "pinned");
        _pinnedMedia = pin ? id : null;
        foreach (var other in menu.Items.OfType<MenuItem>().Where(other => !Equals(other.Tag, "action")))
        {
            other.Tag = pin && other == item ? "pinned" : null;
            if (pin) other.IsChecked = other == item;
        }
        _media?.Pin(_pinnedMedia);
        RenderPageSwitch();
    }
    // The heart of a liked song, in the theme's color for it (NetEase Cloud Music's red in the dark theme).
    private string LikedColor => Look.Hex("liked");
    private void MediaSource_Click(object sender, RoutedEventArgs e)
    {
        if (MediaSourceButton.ContextMenu?.IsOpen == true) { CloseSourceMenu(); return; }
        if (_mediaTrack is null) return;
        var menu = new ContextMenu { Style = (Style)FindResource("MediaSourceMenu") };
        menu.SetValue(SuppressToolTipsProperty, true);
        foreach (var track in SourcesInMenuOrder)
        {
            var state = track.State switch { MediaState.Playing => Loc.T("播放中", "Playing"), MediaState.Paused => Loc.T("已暂停", "Paused"),
                MediaState.Stopped => Loc.T("已停止", "Stopped"), _ => Loc.T("状态未知", "Unknown state") };
            var label = $"{Loc.Label(track.Source)} · {track.Title} · {state}";
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var source = new BrowserLabel { Text = Loc.Label(track.Source), FontSize = 12.5, Foreground = UI.Brush(Look.Primary), MaxWidth = 100,
                TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 6, 0) };
            var title = new MusicMarquee { Text = track.Title, FontSize = 12, Foreground = UI.Brush(Look.Hex("menuDetail")),
                CenterWhenFits = false, IsHitTestVisible = false, Height = 28, Margin = new Thickness(0, 0, 12, 0) };
            var status = new BrowserLabel { Text = state, FontSize = 11, Foreground = UI.Brush(Look.Tertiary), TextWrapping = TextWrapping.NoWrap };
            foreach (var text in new FrameworkElement[] { source, title, status }) text.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(title, 1); Grid.SetColumn(status, 2); row.Children.Add(source); row.Children.Add(title); row.Children.Add(status);
            var item = new MenuItem { Style = (Style)FindResource("MediaSourceMenuItem"), Header = row, IsCheckable = true, IsChecked = track.Id == _mediaTrack?.Id };
            AutomationProperties.SetName(item, label);
            item.Tag = track.Id == _pinnedMedia ? "pinned" : _mediaTracks.Count < 2 ? "single" : null;
            // The pin button marks its click handled, so MenuItem neither selects the row nor closes the menu.
            item.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler((_, e) => { e.Handled = true; ToggleSourcePin(menu, item, track.Id); }));
            item.Click += (_, _) => _media?.Select(track.Id); menu.Items.Add(item);
        }
        ShowToolbarMenu(MediaSourceButton, menu);
    }
    // Guidance shown in place of the transport when Netease runs without SMTC. Both sentences stay at every size:
    // what is required and where to switch it on. Only the type size and the entry's label adapt to the row.
    internal static string SmtcHintWhy => Loc.T("开启网易云的 SMTC 后，才能在这里控制播放", "Turn on SMTC in NetEase to control playback here");
    // The English hint names the menu items as NetEase Cloud Music's Chinese interface shows them.
    internal static string SmtcHintHow => Loc.T("位置：网易云音乐 › 设置 › 系统 › 开启 SMTC", "Where: NetEase Cloud Music › 设置 › 系统 › 开启 SMTC");
    // The song and the form (PageHandover) the media page was last built with: a new song swaps in, a new form (the lyric lines
    // the room holds, the title merged with the artist, the message or the entry shown) morphs in, as when a drag crosses a size step.
    private MediaTrack? _musicSong;
    private string _musicForm = "";
    private bool _musicHadLyrics;
    private long _songArrived;
    private BitmapSource? _musicCoverShown;
    // A new cover fades in over the picture it replaces, which stays under it until the fade ends (null: there was none, or
    // the cover was cleared, and the whole cover fades in). The page is rebuilt several times while a song arrives (its
    // timeline, its lyrics); each rebuild continues the fade from where it is rather than cutting it short.
    private long _coverFadeAt;
    private BitmapSource? _coverFadeUnder;
    private bool CoverFading => Animates && _coverFadeAt != 0 && Environment.TickCount64 - _coverFadeAt < Soft.Move;
    private BitmapSource? CoverUnder => CoverFading ? _coverFadeUnder : null;
    // A cover that comes while one still fades in (the session's thumbnail, then the log's picture of the same song) takes
    // the place of the fading one: the picture under it and the timing stay, so it does not start over from the old song.
    // A cleared cover starts a fade of its own, without the old picture under it, which would otherwise stay on screen.
    private void StartCoverFade(BitmapSource? from, BitmapSource? to)
    {
        if (CoverFading && to is not null) return;
        _coverFadeAt = Environment.TickCount64; _coverFadeUnder = to is null ? null : from;
    }
    private void FadeCover(Border art)
    {
        if (!CoverFading) return;
        double done = Math.Clamp((Environment.TickCount64 - _coverFadeAt) / (double)Soft.Move, 0, 1);
        var fade = Soft.Fade(Curves.Follow(done), 1, (int)Math.Max(1, Soft.Move * (1 - done)), Soft.Follow);
        fade.FillBehavior = System.Windows.Media.Animation.FillBehavior.Stop;
        // Over the previous picture only the new one fades in (MusicVisuals.Cover puts it in Tag), and the previous one is
        // taken away once it has, so it does not show through a cover with transparent parts, and its BitmapSource can be collected.
        fade.Completed += (_, _) => { MusicVisuals.DropUnder(art); if (!CoverFading) _coverFadeUnder = null; };
        (art.Tag as UIElement ?? art).BeginAnimation(OpacityProperty, fade);
    }
    // The titles of a new song rise into place. A rebuild during the change continues it from where it is.
    private void RiseIn(FrameworkElement titles)
    {
        if (!Animates) return;
        double done = Math.Clamp((Environment.TickCount64 - _songArrived) / (double)Soft.Move, 0, 1), start = Curves.Follow(done);
        int left = (int)Math.Max(1, Soft.Move * (1 - done));
        var shift = new TranslateTransform();
        titles.RenderTransform = shift;
        var rise = Soft.Fade(8 * (1 - start), 0, left, Soft.Follow); rise.FillBehavior = System.Windows.Media.Animation.FillBehavior.Stop;
        var fade = Soft.Fade(start, 1, left, Soft.Follow); fade.FillBehavior = System.Windows.Media.Animation.FillBehavior.Stop;
        shift.BeginAnimation(TranslateTransform.YProperty, rise);
        titles.BeginAnimation(OpacityProperty, fade);
    }
    // The players found on this PC, in the order the launcher detects them, take the empty page's top spot; a detection that is
    // running leaves the page as it is until it ends, when the page is built again with the players (RefreshMusicLaunchersAsync
    // clears the render key then, so the key itself need not carry the list). Returns whether the tiles were added.
    private bool AddMusicLaunchers(StackPanel empty)
    {
        // MusicLauncher owns the five-minute cache: ask on every empty-page render so a newly installed player is picked up
        // once it expires. Cached replies are immediate; only a real change rebuilds the tiles.
        _ = RefreshMusicLaunchersAsync();
        if (_musicLaunchers is null) return false;
        if (_musicLaunchers.Count == 0) return false;
        var tiles = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Center };
        foreach (var player in _musicLaunchers) tiles.Children.Add(MusicLauncherTile(player));
        empty.Children.Add(tiles);
        // A failed open reports it here; there is no idle caption below the tiles.
        _musicLauncherNote = UI.Text("", 10.5, Look.Tertiary);
        _musicLauncherNote.TextAlignment = TextAlignment.Center;
        _musicLauncherNote.HorizontalAlignment = HorizontalAlignment.Center;
        _musicLauncherNote.Margin = new Thickness(0, 8, 0, 0);
        _musicLauncherNote.Visibility = Visibility.Collapsed;
        empty.Children.Add(_musicLauncherNote);
        return true;
    }

    private async Task RefreshMusicLaunchersAsync()
    {
        if (_musicLaunchersLoading) return;
        _musicLaunchersLoading = true;
        IReadOnlyList<MusicPlayerTarget> players;
        try { players = await MusicLauncher.DetectAsync(); }
        catch { players = []; }
        _musicLaunchersLoading = false;
        if (_app.Exiting) return;
        // The set of kinds alone is not enough: an upgraded player can move its exe or change its store id without changing
        // which players are listed, and the old tile would then launch a path that no longer exists.
        if (SameLaunchers(_musicLaunchers, players)) return;
        _musicLaunchers = players;
        _musicRenderKey = "";
        if (IsMusicPage) _ = Dispatcher.BeginInvoke(new Action(RenderMusic));
    }

    private static bool SameLaunchers(IReadOnlyList<MusicPlayerTarget>? a, IReadOnlyList<MusicPlayerTarget> b)
    {
        if (a is null || a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
            if (a[i].Kind != b[i].Kind || a[i].Executable != b[i].Executable || a[i].AppUserModelId != b[i].AppUserModelId) return false;
        return true;
    }

    private Button MusicLauncherTile(MusicPlayerTarget player)
    {
        Image? icon = MusicLauncher.Art(player.Kind) is { } art
            ? new Image { Source = art, Width = 34, Height = 34, Stretch = Stretch.Uniform }
            : null;
        // An icon of up to 88 pixels (MusicLauncher.Art) drawn at 34 DIP: without WPF's best downscale filter it looks soft and steps along its edges.
        if (icon is not null) RenderOptions.SetBitmapScalingMode(icon, BitmapScalingMode.HighQuality);
        string opens = Loc.T("打开", "Open ") + MusicLauncher.FullName(player.Kind);
        // The icon says which player it opens: no tooltip, as on the rest of the music page; screen readers still hear the name.
        var tile = new Button { Style = (Style)FindResource("MusicLauncherTile"), Content = icon };
        AutomationProperties.SetName(tile, opens);
        tile.Click += async (_, _) => await OpenMusicPlayer(player, tile);
        return tile;
    }

    // Opening only starts the player. Whether it resumes its last song is the player's own setting; nothing here tells it to play.
    private async Task OpenMusicPlayer(MusicPlayerTarget player, Button tile)
    {
        if (!tile.IsEnabled) return;
        tile.IsEnabled = false;
        if (_musicLauncherNote is not null) _musicLauncherNote.Visibility = Visibility.Collapsed;
        var result = await MusicLauncher.LaunchAsync(player);
        if (!tile.IsLoaded) return;
        tile.IsEnabled = true;
        if (!result.Ok) ShowMusicLauncherError(result.Error);
    }

    private void ShowMusicLauncherError(string? error)
    {
        if (_musicLauncherNote is null) return;
        _musicLauncherNote.Text = Loc.T("无法打开播放器：", "Could not open the player: ") + (error ?? Loc.T("未知错误", "unknown error"));
        _musicLauncherNote.Foreground = UI.Brush(Look.Hex("danger"));
        _musicLauncherNote.Visibility = Visibility.Visible;
    }

    private void RenderMusic()
    {
        // Defer building the expanded Music page while the panel is collapsed; SyncMusicWash flushes _musicStale on expand.
        if (!_expanded && !_preview)
        {
            _musicStale = true;
            // The bar goes off screen with the page: a look at another line ends here, and the page comes back to the line playing.
            _seekPreviewAt = null; _seekPreviewIndex = -1; _seekPreviewMuted = false; _lyricShown = "";
            ReleaseVolume(); SyncMusicWash(); return;
        }
        _musicStale = false;
        // Only a page that was on screen hands over; one that arrives by the page switch or with the panel opening comes in whole.
        bool shown = MusicContent.IsVisible && _expanded && !_preview;
        RefreshStatus();
        ShowPageContent(DeckPage.Music);
        SyncMusicWash();
        ModelToolbar.Visibility = Visibility.Collapsed; ApplicationPages.Visibility = Visibility.Collapsed; ClockLabel.Visibility = Visibility.Visible;
        double h = ContentCanvas.Height, w = ContentCanvas.Width;
        var track = _mediaTrack;
        if (_seeking && _seekTrack is { } seeking && track is not null && SameMediaSong(seeking, track))
        { UpdateMusicPosition(); return; }
        bool playerLyrics = track?.IsQqMusic == true && _lyrics.Lines.Count == 0 && !_lyrics.Instrumental;
        bool hasPlayerLyric = playerLyrics && Settings.LyricsEnabled && !string.IsNullOrWhiteSpace(track?.CurrentLyric) && track?.State != MediaState.Stopped;
        bool hasLyrics = playerLyrics ? hasPlayerLyric : (_lyrics.Lines.Count > 0 || _lyrics.Instrumental) && Settings.LyricsEnabled;
        // Loading / none / unavailable take the lyric slot when lyrics are on and there is nothing to show yet.
        string lyricsStatus = Settings.LyricsEnabled && track is not null && !hasLyrics ? LyricsStatusLabel : "";
        bool lyricsArea = hasLyrics || lyricsStatus.Length > 0;
        bool logMode = track?.IsNeteaseLog == true;
        bool appleEntry = track is { IsAppleMusic: true } && _media?.AppleMusicFullControl == false;
        bool cloudyEntry = track?.Source == "Cloudy" && _media?.CloudyFullControl == false;
        bool kugouEntry = track is { IsKugou: true } && (_media?.CanEnableKugouFullControl == true || _media?.RestartingKugou == true);
        bool showSmtcHint = logMode && track is { CanToggle: false, CanPrevious: false, CanNext: false }
            && _media?.RestartingNetease != true && _media?.Error is null;
        string message = _media?.RestartingNetease == true ? Loc.T("正在重启网易云…", "Restarting NetEase Cloud Music…")
            : _media?.RestartingKugou == true ? Loc.T("正在重启酷狗…", "Restarting KuGou Music…")
            : _media?.Error ?? (track is { IsKugou: true } && _media?.KugouError is { } kugouError ? Loc.T("未能启用酷狗完整控制：", "KuGou full control could not be enabled: ") + kugouError : "");
        var modes = track is null ? [] : MusicPlaybackModes.Supported(track);
        // While the timeline is held (MusicTimelineHold) the bar stays in its place, empty and without times.
        bool timeline = track?.HasTimeline == true || track is not null && _timelineHold.Holds(DateTimeOffset.UtcNow);
        var layout = MusicLayout.Calculate(w, h, lyricsArea, timeline, message.Length > 0, logMode || appleEntry || cloudyEntry || kugouEntry, transport: !showSmtcHint,
            lyricsExpected: Settings.LyricsEnabled);
        var c = layout.Metrics;
        ApplyPageHeader(PanelHeader.Music(c));
        bool animate = Animates;
        // In the column layout the lyrics, or a message, take a column of their own right of the titles; with neither the titles
        // have the width.
        // With neither the cover nor the lyrics the page has only the titles, and no layout to choose: they are centred, the
        // equalizer under them, as the column layout draws them without a lyrics column (bare).
        bool bare = !Settings.MusicPageCover && !Settings.LyricsEnabled;
        bool splitLyrics = Settings.MusicLyricsLayout == MusicLyricsLayout.Columns && !bare;
        bool lyricColumn = splitLyrics && (lyricsArea || message.Length > 0);
        bool albumPending = (splitLyrics || bare) && track is not null && AlbumPending(track);
        string key = $"{track?.Id}|{albumPending}|{track?.SongCacheKey}|{logMode}|{appleEntry}|{cloudyEntry}|{kugouEntry}|{_media?.RestartingNetease}|{_media?.RestartingKugou}|{track?.State}|{track?.CanToggle}|{track?.CanPrevious}|{track?.CanNext}|{track?.CanSeek}|{track?.CanRepeat}|{track?.CanShuffle}|{track?.Shuffle}|{track?.Repeat}|{track?.CanLike}|{track?.Liked}|{track?.HasTimeline}|{timeline}|{playerLyrics}|{hasPlayerLyric}|{_lyricsState}|{w}|{h}|{LyricsForm(_lyrics).GetHashCode()}|{(track is null ? false : LyricsAwaitTimeline(track))}|{_mediaCover?.GetHashCode()}|{_media?.Error}|{_media?.KugouError}|{Settings.LyricsEnabled}|{Settings.MusicPageCover}|{Settings.MusicLyricsLayout}|{Settings.MusicLyricsAlign}|{Settings.MusicCaptionOrder}|{Settings.EqualizerColor}|{Settings.EqualizerCustomColor}|{Settings.MusicLyricColor}|{Settings.MusicLyricCustomColor}|{Settings.MusicEqualizerBars}|{Settings.UiFont}|{Loc.Language}|{animate}";
        // The page is otherwise the same, but the player's volume moves while the page is folded, where its notices only keep
        // the state: the speaker and its lever are brought up to it here, as this is where the page comes back into view.
        if (_musicRenderKey == key)
        {
            StartVolumeWatch();
            if (_musicVolume is not null && _volumeSize > 0)
            {
                PaintVolumeIcon(_volumeMuted ? 0 : _volumeLevel ?? 0);
                _musicVolume.IsEnabled = _volumeLevel is not null;
                UpdateVolumeLever();
            }
            UpdateMusicPosition(); return;
        }
        _musicRenderKey = key;
        // Lyrics that arrive after the song, or come and go with the player's line, only fade in their own lines (lyricsArrive):
        // the form counts the lyric lines the room holds, not whether lyrics are there.
        // The stacked layout's lyric room is part of its form; the column layout lays its lines out on its own (Columns) and does
        // not morph when the stacked room changes.
        string form = $"{track is null}|{(splitLyrics || bare ? -1 : layout.LyricRoom)}|{layout.MergeTitle}|{layout.ShowFullControl}|{layout.ShowMessage}|{Settings.LyricsEnabled}|{Settings.MusicPageCover}|{Settings.MusicLyricsLayout}|{lyricColumn}|{showSmtcHint}|{timeline}|{albumPending}";
        bool lyricsShown = hasLyrics;
        bool lyricsArrive = shown && lyricsShown && !_musicHadLyrics && Animates;
        _musicHadLyrics = lyricsShown;
        // A new song changes the titles and perhaps the cover; the rest of the page is the same and stays still. The titles
        // rise into place (RiseIn) and a new cover fades in. A player announces a song in a few updates (title, artist, and a
        // timeline that may go and come back); the first starts the change and the rest carry it on instead of starting it
        // again, and a form that changes during it is taken at once rather than morphed twice.
        if (shown && animate && !ReferenceEquals(_mediaCover, _musicCoverShown)) StartCoverFade(_musicCoverShown, _mediaCover);
        _musicCoverShown = _mediaCover;
        // The same song filled in later (its album, its full artist list, its id, its length) is not a new song: its titles do not
        // rise again.
        bool newSong = track is not null && (_musicSong is not { } before || before.Id != track.Id || !SameMediaSong(before, track));
        if (shown && newSong && Environment.TickCount64 - _songArrived >= Soft.Move) _songArrived = Environment.TickCount64;
        long sinceSong = Environment.TickCount64 - _songArrived;
        bool songChanging = sinceSong < Soft.Move;
        // A slow player may bring the timeline back a little after the move: the form is not morphed for twice its length.
        var motion = shown && form != _musicForm && sinceSong >= 2 * Soft.Move ? Handover.Morph : Handover.None;
        _musicSong = track; _musicForm = form;
        // Transport buttons that stay glide to their new places. While the panel is dragged they follow it frame by frame like
        // the rest of the page, and glide only when its form changes.
        bool glide = shown && animate && (!Resizing || motion != Handover.None);
        // Keep the transport layer attached: replacing a hovered button restarts
        // hit testing and its fade-in on every metadata, artwork or lyric update.
        _handover.Hold(MusicContent, keep: _musicControls);
        _musicSeek = null; _musicElapsed = null; _musicDuration = null; _lastElapsedSec = _lastDurationSec = -1; _musicEqualizer = null; _musicTitle = null; _lyricCurrent = null; _lyricNext = null; _lyricBefore.Clear(); _lyricAfter.Clear(); _lyricView = null; _lyricStack = null; _lyricLeaving = null; _musicMessage = null; _musicInfo = null;
        // The page is laid out from its top (MusicLayout), so the bottom margin only sets how far the content area reaches. The
        // transport's ink ends at the body's bottom, but the buttons' hover circles reach below it into the margin; the area
        // therefore reaches the panel's bottom, so a picture or clip of the area keeps the circles whole. The empty page is
        // centred in the body and keeps the margin.
        MusicContent.Margin = new Thickness(c.Side, 0, c.Side, track is null ? c.Bottom : 0);
        if (track is null)
        {
            MusicContent.Children.Clear(); _musicControls = null; _musicFullControl = null; _musicSmtcHint = null; _musicControlButtons.Clear();
            _musicVolume = null; CloseVolumeLever(); _volumeLeverBuilt = default;
            var empty = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, MaxWidth = Math.Max(200, w - 60) };
            // The installed players take the top spot that the music icon used to hold; without any, the icon stays in its place.
            if (!AddMusicLaunchers(empty))
            {
                var icon = MusicVisuals.Icon("music", 26, look: Look); icon.HorizontalAlignment = HorizontalAlignment.Center; empty.Children.Add(icon);
            }
            var idle = UI.Fixed(Loc.T("没有正在播放的媒体", "Nothing is playing"), 14, 22, Look.Secondary); idle.HorizontalAlignment = HorizontalAlignment.Center; idle.Margin = new Thickness(0, 10, 0, 0); empty.Children.Add(idle);
            if (_media?.Error is { } error)
            {
                var hint = UI.Line(error, 11.5, Look.Tertiary); hint.TextWrapping = TextWrapping.Wrap; hint.TextAlignment = TextAlignment.Center; hint.HorizontalAlignment = HorizontalAlignment.Center; empty.Children.Add(hint);
            }
            MusicContent.Children.Add(empty); _handover.Release(empty, motion); return;
        }
        var body = new Grid();
        bool synchronized = playerLyrics || _lyrics.CanSynchronize(track) || LyricsAwaitTimeline(track);
        if (splitLyrics || bare) MusicColumns(body, layout, track, lyricColumn, hasLyrics, synchronized, playerLyrics, message, lyricsStatus, shown && songChanging, lyricsArrive);
        else
        {
            // Without the cover the titles' column can sit against the page's left edge or be centred (MusicLyricsAlign).
            bool centered = !Settings.MusicPageCover && Settings.MusicLyricsAlign == MusicLyricsAlign.Center;
            var upper = new Grid { Height = layout.Cover, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, layout.CoverY, 0, 0) };
            upper.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Settings.MusicPageCover ? layout.Cover : 0) });
            upper.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Settings.MusicPageCover ? c.Gap : 0) });
            upper.ColumnDefinitions.Add(new ColumnDefinition());
            body.Children.Add(upper);
            var art = MusicVisuals.Cover(_mediaCover, layout.Cover, layout.CoverRadius, outlined: true, look: Look, under: CoverUnder);
            art.Visibility = Settings.MusicPageCover ? Visibility.Visible : Visibility.Collapsed;
            art.RenderTransformOrigin = new Point(.5, .5); art.RenderTransform = _musicCoverScale;
            Soft.Glide(_musicCoverScale, ScaleTransform.ScaleXProperty, track.State == MediaState.Paused ? .94 : 1, animate, Soft.Move);
            Soft.Glide(_musicCoverScale, ScaleTransform.ScaleYProperty, track.State == MediaState.Paused ? .94 : 1, animate, Soft.Move);
            AutomationProperties.SetName(art, Loc.T("专辑封面", "Album cover")); upper.Children.Add(art);
            AttachCoverFocus(art);
            FadeCover(art);
            var right = new Grid(); Grid.SetColumn(right, 2); upper.Children.Add(right);
            int lyricLines = playerLyrics ? Math.Min(1, layout.LyricLines) : layout.LyricLines;
            // With the lyrics switched off no line comes under the titles, so they stand at the middle of the upper part's height
            // instead of its top; a message, when one shows, has its line under them. With the lyrics on the titles keep the top
            // whether or not a song has lyrics, so they do not move when the lyrics arrive. The equalizer keeps the top right
            // corner either way, and the title the room left of it.
            bool alone = !Settings.LyricsEnabled;
            right.RowDefinitions.Add(new RowDefinition { Height = alone ? new GridLength(1, GridUnitType.Star) : new GridLength(layout.HeaderHeight) });
            right.RowDefinitions.Add(new RowDefinition { Height = alone ? GridLength.Auto : new GridLength(1, GridUnitType.Star) });
            double equalizerWidth = MusicEqualizerWidth(c);
            var header = new Grid();
            // Centred, the titles take the page's whole width, so their centre is the page's, and the equalizer stands over the
            // end of the title's line. The title keeps clear of it and leaves as much room free at its left (MusicTitleFit
            // .CenteredRoom), so it stays centred and scrolls within what is left; the artist's line, below the bars, has the
            // whole width. At the middle of the height the titles may stand lower than the equalizer, and then they have the
            // whole width as well: the title's room is cut only where the two share a line (their top is taken as if a message
            // had its line under them, which raises them a little).
            bool sharesLine = !alone || (layout.Cover - layout.HeaderHeight - c.MiddleGap - c.LyricLine) / 2 < (c.TitleLine + c.Equalizer) / 2 + 2;
            if (!centered && sharesLine)
            {
                header.ColumnDefinitions.Add(new ColumnDefinition());
                header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(equalizerWidth + MusicTitleFit.EqualizerGap) });
            }
            var titles = new StackPanel { VerticalAlignment = alone ? VerticalAlignment.Center : VerticalAlignment.Top };
            // The title shares its line with the equalizer, so its room shrinks as the bars grow (MusicTitleFit); it rests when it
            // fits and scrolls when it does not. The merged title of a short page carries the artist as a second run.
            var title = PageTitle(track, c, center: centered, merge: layout.MergeTitle); titles.Children.Add(title);
            if (centered) title.Margin = new Thickness(MusicTitleFit.CenteredInset(equalizerWidth), 0, MusicTitleFit.CenteredInset(equalizerWidth), 0);
            if (!layout.MergeTitle)
            {
                string artist = string.Join(" · ", new[] { track.Artist, track.Album }.Where(s => s.Length > 0));
                var line = UI.Fixed(artist, c.Artist, c.ArtistLine, Look.Secondary); line.TextAlignment = centered ? TextAlignment.Center : TextAlignment.Left; titles.Children.Add(line);
                ShowCutText(line, artist);
            }
            header.Children.Add(titles);
            if (shown && songChanging) RiseIn(titles);
            _musicEqualizer = new MusicEqualizer { Bars = Settings.MusicEqualizerBars, Width = equalizerWidth, Height = c.Equalizer, Color = EqualizerColor, HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, (c.TitleLine - c.Equalizer) / 2, 0, 0) };
            if (header.ColumnDefinitions.Count > 0) Grid.SetColumn(_musicEqualizer, 1); else Panel.SetZIndex(_musicEqualizer, 1);
            header.Children.Add(_musicEqualizer); right.Children.Add(header);

            var middle = new Grid(); Grid.SetRow(middle, 1); right.Children.Add(middle); _musicInfo = middle;
            if (hasLyrics && lyricLines > 0 && synchronized)
            {
                var align = centered ? TextAlignment.Center : TextAlignment.Left;
                // The lyrics take the room under the titles, as MusicLayout.Calculate counts their lines.
                double room = layout.MiddleHeight - c.MiddleGap;
                var (font, line, wrap) = MusicLayout.CurrentLyricMetrics(c, room, lyrics: true);
                middle.Children.Add(BuildTimedLyrics(c, font, line, wrap, room, align, layout.ShowMessage ? Visibility.Collapsed : Visibility.Visible));
            }
            else if (hasLyrics && lyricLines > 0)
            {
                var text = UI.Line(_lyrics.Instrumental && _lyrics.Lines.Count == 0 ? "♪" : string.Join("\n", _lyrics.Lines.Select(line => line.Text)), c.Lyric, Look.Secondary);
                text.TextWrapping = TextWrapping.Wrap; text.TextAlignment = centered ? TextAlignment.Center : TextAlignment.Left;
                text.LineHeight = c.LyricLine; text.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
                var lyrics = new ScrollViewer { Content = text, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                    VerticalAlignment = VerticalAlignment.Center, Height = lyricLines * c.LyricLine, CanContentScroll = false, Visibility = layout.ShowMessage ? Visibility.Collapsed : Visibility.Visible };
                AutomationProperties.SetName(lyrics, Loc.T("歌词", "Lyrics")); middle.Children.Add(lyrics);
            }
            else if (lyricsStatus.Length > 0 && lyricLines > 0)
            {
                var status = LyricsStatusBlock(lyricsStatus, c.Lyric, c.LyricLine, centered);
                status.Visibility = layout.ShowMessage ? Visibility.Collapsed : Visibility.Visible;
                middle.Children.Add(status);
            }
            if (lyricsArrive) { var fade = Soft.Fade(0, 1, Soft.Move, Soft.Follow); fade.FillBehavior = System.Windows.Media.Animation.FillBehavior.Stop; middle.BeginAnimation(OpacityProperty, fade); }
            if (layout.MiddleHeight >= c.MiddleGap + c.LyricLine)
            {
                // One line; a longer message (a failed full control connection) is read whole in its tooltip, like a cut title.
                _musicMessage = UI.Fixed(message, c.Lyric, c.LyricLine, Look.Tertiary); ShowCutText(_musicMessage, message);
                _musicMessage.TextAlignment = centered ? TextAlignment.Center : TextAlignment.Left;
                if (alone) _musicMessage.Margin = new Thickness(0, c.MiddleGap, 0, 0);
                _musicMessage.Visibility = layout.ShowMessage ? Visibility.Visible : Visibility.Collapsed; middle.Children.Add(_musicMessage);
            }
        }
        if (timeline)
        {
            var times = new Grid { Height = c.TimeLine, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, layout.TimesY, 0, 0), IsHitTestVisible = false };
            _musicElapsed = UI.Fixed("", c.Time, c.TimeLine, Look.Secondary); times.Children.Add(_musicElapsed);
            _musicDuration = UI.Fixed("", c.Time, c.TimeLine, Look.Secondary); _musicDuration.HorizontalAlignment = HorizontalAlignment.Right; times.Children.Add(_musicDuration);
            foreach (var time in new[] { _musicElapsed, _musicDuration }) Typography.SetNumeralAlignment(time, FontNumeralAlignment.Tabular);
            body.Children.Add(times);
            _musicSeek = new MusicSeekSlider { Style = (Style)FindResource("MusicSeek"), RestHeight = c.Bar, HoverHeight = c.BarHover, BarHeight = c.Bar,
                Accent = ((SolidColorBrush)_musicAccent).Color, DurationSeconds = track.Duration.TotalSeconds, Height = c.SeekRow, AnimationsEnabled = animate, IsEnabled = track.CanSeek && track.HasTimeline,
                VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, layout.ProgressY, 0, 0) };
            AutomationProperties.SetName(_musicSeek, Loc.T("播放进度", "Playback position"));
            // Slider handles move-to-point before instance handlers; observe that handled event too.
            _musicSeek.AddHandler(PreviewMouseLeftButtonDownEvent, new MouseButtonEventHandler((sender, _) =>
            {
                var seek = (Slider)sender; BeginSeek(seek);
                var sliderTrack = seek.Template.FindName("PART_Track", seek) as System.Windows.Controls.Primitives.Track;
                // Track clicks do not capture in WPF. Keep the release even if it is outside the bar.
                if (_seeking && Mouse.LeftButton == MouseButtonState.Pressed && sliderTrack?.Thumb.IsMouseOver != true) seek.CaptureMouse();
            }), true);
            _musicSeek.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler((sender, _) => BeginSeek((Slider)sender)), true);
            _musicSeek.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler(async (_, e) =>
            {
                if (e.Canceled) { _seeking = false; _seekTrack = null; if (_musicSeek is MusicSeekSlider slider) slider.Seeking = false; UpdateMusicPosition(); }
                else await CommitSeek();
            }), true);
            _musicSeek.AddHandler(MouseLeftButtonUpEvent, new MouseButtonEventHandler(async (_, _) => await CommitSeek()), true);
            _musicSeek.LostMouseCapture += async (_, _) => { if (_seeking && _musicSeek?.IsMouseCaptureWithin == false) await CommitSeek(); };
            _musicSeek.ValueChanged += (_, _) => { if (!_updatingSeek && _seeking) { UpdateSeekLabels(_musicSeek.Value); PreviewSeekLyric(_musicSeek); } };
            _musicSeek.MouseMove += (_, _) => PreviewSeekLyric(_musicSeek);
            _musicSeek.MouseLeave += (_, _) => { _seekPreviewMuted = false; if (!_seeking) ClearSeekPreview(); };
            // The wheel over the bar: the song moves five seconds a step and plays on from there, as a click on the bar does.
            _musicSeek.MouseWheel += async (_, e) =>
            {
                e.Handled = true;
                var seek = _musicSeek;
                if (seek is null || _mediaTrack is not { CanSeek: true, HasTimeline: true } track) return;
                double step = (e.Delta > 0 ? 5 : -5) / Math.Max(1, track.Duration.TotalSeconds);
                _seekTrack = track; _seeking = true;
                if (seek is MusicSeekSlider slider) slider.Seeking = true;
                seek.Value = Math.Clamp(seek.Value + step, 0, 1);
                UpdateSeekLabels(seek.Value);
                await CommitSeek();
            };
            _musicSeek.PreviewKeyUp += async (_, e) => { if (e.Key is Key.Left or Key.Right or Key.Home or Key.End or Key.PageDown or Key.PageUp) { _seekTrack = _mediaTrack; _seeking = true; await CommitSeek(); } };
            body.Children.Add(_musicSeek);
        }
        if (_musicControls is null)
        {
            _musicControls = new Canvas { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
            MusicContent.Children.Add(_musicControls);
        }
        var controls = _musicControls;
        controls.Width = layout.BodyWidth; controls.Height = c.Play;
        controls.Margin = new Thickness(0, layout.ControlsY, 0, 0);
        var visibleControls = new HashSet<MediaCommand>();
        void Add(MediaCommand id, string name, string glyph, double size, double x, bool enabled, Func<Task> command, bool mode = false, bool single = false, string? color = null)
        {
            visibleControls.Add(id);
            if (!_musicControlButtons.TryGetValue(id, out var slot))
            {
                var created = new MusicControlButton { Style = (Style)FindResource("MusicControl") };
                created.Click += async (_, _) =>
                {
                    if (InputManager.Current.MostRecentInputDevice is MouseDevice or StylusDevice or TouchDevice) _musicPointerClick = (id, Environment.TickCount64);
                    if (created.Tag is Func<Task> execute) await execute();
                };
                slot = (created, ""); controls.Children.Add(created);
            }
            var button = slot.Button;
            string iconKey = $"{glyph}|{size}|{mode}|{single}|{color}|{Look.Generation}";
            if (slot.Icon != iconKey)
            {
                UIElement icon = MusicVisuals.Icon(glyph, size, UI.Brush(color ?? (mode ? Look.Secondary : Look.Primary)), Look);
                if (single)
                {
                    var container = new Grid { Width = size, Height = size }; container.Children.Add(icon);
                    var singleLabel = UI.CenteredSymbol("1", c.Mode <= 14 ? 7 : c.Mode >= 22 ? 10 : 9, Look.Secondary);
                    singleLabel.HorizontalAlignment = HorizontalAlignment.Center;
                    container.Children.Add(singleLabel); icon = container;
                }
                // A glyph changed by a click on it (play and pause, the playback mode, the heart) grows into place from nearly its
                // size instead of switching (motion-review F10); one changed by a media key, the keyboard or the player itself
                // switches at once.
                bool clicked = _musicPointerClick is { } click && click.Id == id && GlyphGrowth.Grows(click.At, Environment.TickCount64);
                if (clicked) _musicPointerClick = null;
                if (glide && clicked && button.IsVisible && slot.Icon.Length > 0 && icon is FrameworkElement grown)
                {
                    var scale = new ScaleTransform(GlyphGrowth.From, GlyphGrowth.From);
                    grown.RenderTransformOrigin = new Point(.5, .5); grown.RenderTransform = scale;
                    var grow = Soft.Fade(GlyphGrowth.From, 1, GlyphGrowth.Milliseconds); grow.FillBehavior = System.Windows.Media.Animation.FillBehavior.Stop;
                    scale.ScaleX = scale.ScaleY = 1;
                    scale.BeginAnimation(ScaleTransform.ScaleXProperty, grow); scale.BeginAnimation(ScaleTransform.ScaleYProperty, grow);
                    // Keep Cloudy's heart visible as the socket reply replaces its outline with a fill or vice versa.
                    if (id != MediaCommand.Like || track?.Source != "Cloudy")
                    {
                        var fade = Soft.Fade(0, 1, GlyphGrowth.Milliseconds);
                        fade.FillBehavior = System.Windows.Media.Animation.FillBehavior.Stop;
                        grown.BeginAnimation(OpacityProperty, fade);
                    }
                }
                button.Content = icon;
            }
            _musicControlButtons[id] = (button, iconKey);
            button.Width = size + 16; button.Height = size + 16;
            button.IsEnabled = enabled; button.AnimationsEnabled = animate; button.Tag = command;
            bool moves = glide && button.IsVisible;
            PageHandover.Glide(button, Canvas.LeftProperty, x - 8, moves);
            PageHandover.Glide(button, Canvas.TopProperty, (c.Play - size) / 2 - 8, moves);
            AutomationProperties.SetName(button, name);
        }
        // The player's own volume ends the transport row: a speaker carrying one more wave for each level of three. The wheel
        // over it turns the player's sessions down or up, and resting on it opens a lever.
        double likeX = layout.TripletX + layout.TripletWidth + (layout.TripletX - layout.ModeX - c.Mode);
        // The like button needs full control; the entry asks for it, so the two never show together. When there is no like,
        // the speaker takes that slot rather than being pushed to the right edge, where it would cover the entry and leave a
        // wide gap after the transport. The clamp still keeps it inside the body on the narrowest panel.
        // The slot on that side carries the heart, or the repeat switch where the player keeps two switches (SeparateModes):
        // the speaker goes after whichever of them shows, so neither is covered.
        bool likeShown = !showSmtcHint && track is { CanLike: true };
        bool rightSlot = likeShown || !showSmtcHint && track is { SeparateModes: true };
        // After the heart or the repeat switch, the speaker is a little smaller than that glyph and stands in the room left between
        // it and the body's right edge, three fifths of the spare room after it: a full transport gap after it put the speaker
        // against the edge. Alone in the slot, next to the larger transport glyphs, it is drawn a quarter larger than the mode
        // glyphs and keeps the slot's centre.
        double volumeSize = rightSlot ? Math.Round(c.Mode * .88) : Math.Round(c.Mode * 1.25);
        double volumeX = rightSlot
            ? likeX + c.Mode + Math.Round((layout.BodyWidth - likeX - c.Mode - volumeSize) * .6)
            : likeX + Math.Round((c.Mode - volumeSize) / 2);
        volumeX = Math.Min(volumeX, layout.BodyWidth - volumeSize / 2 - 8);
        if (_musicVolume is null)
        {
            var created = new MusicControlButton { Style = (Style)FindResource("MusicControl") };
            created.MouseWheel += (_, e) => { e.Handled = true; TurnVolume(e.Delta > 0 ? .03 : -.03); };
            created.Click += (_, _) => ToggleVolumeMute();
            created.MouseEnter += (_, _) => ShowVolumeLever(true);
            created.MouseLeave += (_, _) => ShowVolumeLever(false);
            AutomationProperties.SetName(created, Loc.T("音量", "Volume"));
            _musicVolume = created; controls.Children.Add(created);
        }
        bool showVolume = !showSmtcHint && volumeX >= 0;
        if (showVolume) StartVolumeWatch(); else StopVolumeWatch();
        _volumeSize = volumeSize; _volumeLook = Look;
        PaintVolumeIcon(_volumeMuted ? 0 : _volumeLevel ?? 0, force: _musicVolume.Content is null);
        _musicVolume.Width = _musicVolume.Height = volumeSize + 16;
        _musicVolume.Visibility = showVolume ? Visibility.Visible : Visibility.Collapsed;
        _musicVolume.IsEnabled = _volumeLevel is not null;
        PageHandover.Glide(_musicVolume, Canvas.LeftProperty, volumeX - 8, glide);
        PageHandover.Glide(_musicVolume, Canvas.TopProperty, (c.Play - volumeSize) / 2 - 8, glide);
        if (track is { SeparateModes: true })
        {
            // Two switches instead of the mode button: shuffle in its place left of previous, repeat in the heart's place
            // right of next. A switch that is on is drawn in the primary color, one that is off in the tertiary. A player that
            // names neither state offers no switch: it is not shown as merely off.
            string On(bool on) => on ? Look.Primary : Look.Tertiary;
            if (track.CanShuffle)
                Add(MediaCommand.Shuffle, Loc.T("随机播放 · ", "Shuffle · ") + (track.Shuffle ? Loc.T("开", "on") : Loc.T("关", "off")), "shuffle",
                    c.Mode, layout.ModeX, true, () => RunMediaCommand(track, MediaCommand.Shuffle), true, color: On(track.Shuffle));
            if (track.CanRepeat)
                Add(MediaCommand.Repeat, Loc.T("重复 · ", "Repeat · ") + (track.Repeat switch
                    { MediaRepeat.List => Loc.T("全部", "all"), MediaRepeat.Track => Loc.T("单曲", "one"), _ => Loc.T("关", "off") }), "repeat",
                    c.Mode, layout.TripletX + layout.TripletWidth + (layout.TripletX - layout.ModeX - c.Mode), true,
                    () => RunMediaCommand(track, MediaCommand.Repeat), true, track.Repeat == MediaRepeat.Track, On(track.Repeat != MediaRepeat.None));
        }
        else if (modes.Count > 0)
        {
            var mode = MusicPlaybackModes.Current(track);
            Add(MediaCommand.Repeat, Loc.T("播放模式 · ", "Playback mode · ") + MusicPlaybackModes.Label(mode), mode == MusicPlaybackMode.Shuffle ? "shuffle" : mode == MusicPlaybackMode.Order ? "sequential" : "repeat",
                c.Mode, layout.ModeX, true, () => CyclePlaybackMode(track), true, mode == MusicPlaybackMode.Track);
        }
        // The full-control entry never moves the transport. It shortens its label step by step to the room it is given.
        double EntryWidth(string label)
        {
            var probe = new BrowserLabel { Text = label, FontFamily = UI.TextFont, FontSize = c.Time };
            probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            return Math.Ceiling(probe.DesiredSize.Width) + MusicLayout.FullControlChrome;
        }
        string? entryLabel = null; double entryWidth = 0;
        if (showSmtcHint)
        {
            // Without SMTC the transport cannot do anything, so its row carries the explanation instead of three dead glyphs.
            // The wording is fixed; the row is fitted by trying the full entry label first, then smaller type, then the short label.
            if (_musicSmtcHint is null)
            {
                _musicSmtcHint = new BrowserLabel { FontFamily = UI.TextFont, TextWrapping = TextWrapping.Wrap, LineStackingStrategy = LineStackingStrategy.BlockLineHeight };
                AutomationProperties.SetName(_musicSmtcHint, Loc.T("SMTC 提示", "SMTC hint")); controls.Children.Add(_musicSmtcHint);
            }
            var hint = _musicSmtcHint; hint.Visibility = Visibility.Visible; hint.Inlines.Clear();
            hint.Inlines.Add(new Run(SmtcHintWhy) { Foreground = UI.Brush(Look.Tertiary) });
            hint.Inlines.Add(new LineBreak());
            hint.Inlines.Add(new Run(SmtcHintHow) { Foreground = UI.Brush(Look.Secondary) });
            var sizes = Enumerable.Range(0, 4).Select(step => c.Time - step * .5).Where(size => size >= 9.5);
            bool fitted = false;
            foreach (var label in layout.ShowFullControl ? MusicLayout.FullControlLabels : [""])
            {
                double reserve = label.Length > 0 ? EntryWidth(label) : 0;
                foreach (double size in sizes)
                {
                    double width = layout.BodyWidth - (reserve > 0 ? reserve + MusicLayout.FullControlGap : 0);
                    hint.FontSize = size; hint.LineHeight = Math.Max(12, Math.Round(size * 1.25)); hint.Width = width;
                    hint.Measure(new Size(width, double.PositiveInfinity));
                    if (hint.DesiredSize.Height <= c.Play + 2) { fitted = true; break; }
                }
                if (label.Length > 0) { entryLabel = label; entryWidth = reserve; }
                if (fitted) break;
            }
            Canvas.SetLeft(hint, 0); Canvas.SetTop(hint, Math.Floor((c.Play - hint.DesiredSize.Height) / 2));
        }
        else
        {
            if (_musicSmtcHint is not null) _musicSmtcHint.Visibility = Visibility.Collapsed;
            double gx = layout.TripletX;
            Add(MediaCommand.Previous, Loc.T("上一首", "Previous"), "previous", c.Skip, gx, track.CanPrevious, () => RunMediaCommand(track, MediaCommand.Previous)); gx += c.Skip + layout.ControlGap;
            Add(MediaCommand.PlayPause, track.State == MediaState.Playing ? Loc.T("暂停", "Pause") : Loc.T("播放", "Play"), track.State == MediaState.Playing ? "pause" : "play", c.Play, gx, track.CanToggle, () => RunMediaCommand(track, MediaCommand.PlayPause)); gx += c.Play + layout.ControlGap;
            Add(MediaCommand.Next, Loc.T("下一首", "Next"), "next", c.Skip, gx, track.CanNext, () => RunMediaCommand(track, MediaCommand.Next));
            // The heart mirrors the mode button: right of next, as far from it as the mode button is from previous. Only
            // full control offers it, and the full-control entry, which shares this side, appears only without full control.
            if (track.CanLike)
                Add(MediaCommand.Like, track.Liked ? Loc.T("取消喜欢", "Unlike") : Loc.T("喜欢", "Like"), track.Liked ? "liked" : "like", c.Mode,
                    layout.TripletX + layout.TripletWidth + (layout.TripletX - layout.ModeX - c.Mode), true, () => RunMediaCommand(track, MediaCommand.Like), mode: true, color: track.Liked ? LikedColor : null);
            if (layout.ShowFullControl)
            {
                // The entry shares this edge with the speaker. Budget from the speaker's real right edge, not the trio's:
                // otherwise the label is measured into space the speaker already covers and the two overlap on narrow panels.
                double entryRoom = Math.Max(0, layout.BodyWidth - (showVolume ? volumeX + volumeSize + 8 : 0) - MusicLayout.FullControlGap);
                foreach (var label in MusicLayout.FullControlLabels)
                    if ((entryWidth = EntryWidth(label)) <= entryRoom) { entryLabel = label; break; }
            }
        }
        foreach (var (id, slot) in _musicControlButtons)
            slot.Button.Visibility = visibleControls.Contains(id) ? Visibility.Visible : Visibility.Collapsed;
        if (entryLabel is not null)
        {
            if (_musicFullControl is null)
            {
                _musicFullControl = new Button { Style = (Style)FindResource("PanelTextButton"), FontFamily = UI.TextFont, Padding = new Thickness(6, 2, 6, 2),
                    Height = 26, HorizontalContentAlignment = HorizontalAlignment.Right };
                AutomationProperties.SetName(_musicFullControl, MusicLayout.FullControlLabels[0]);
                _musicFullControl.Click += async (_, _) =>
                {
                    if (_mediaTrack?.IsAppleMusic == true) EnableAppleMusicControl();
                    else if (_mediaTrack?.Source == "Cloudy")
                    {
                        var settings = Settings.Copy(); settings.CloudyFullControl = true;
                        _app.UpdateSettingsFor(Profile, settings);
                    }
                    else if (_mediaTrack?.IsKugou == true) await EnableKugouControl();
                    else await EnableNeteaseControl();
                };
                controls.Children.Add(_musicFullControl);
            }
            var enable = _musicFullControl; enable.IsEnabled = _media?.RestartingNetease != true && _media?.RestartingKugou != true;
            // The app-wide TextBlock style wraps; pixel snapping must never push the last character to a second line.
            enable.Width = entryWidth;
            enable.Content = new BrowserLabel { Text = entryLabel, FontFamily = UI.TextFont, FontSize = c.Time, TextWrapping = TextWrapping.NoWrap };
            Canvas.SetLeft(enable, layout.BodyWidth - entryWidth); Canvas.SetTop(enable, (c.Play - 26) / 2);
        }
        if (_musicFullControl is not null) _musicFullControl.Visibility = entryLabel is not null ? Visibility.Visible : Visibility.Collapsed;
        MusicContent.Children.Insert(0, body); _handover.Release(body, motion); UpdateMusicPosition();
    }
    // ----- The player's own volume -----

    // The level also moves without the wheel or the lever: the player's own slider, the music gesture's drag, the system mixer.
    // The sessions tell of every such change themselves (PlayerVolume.Changed), and of the player's new sessions and the devices'
    // changes (PlayerVolume.Stale), so nothing is polled: a page rendered again with the watch in place reads nothing. A player
    // that has not opened a session yet is waited for the same way (_volumeWait) rather than looked for at each render: opening
    // the sessions costs about 5 ms of CPU (measured 2026-12-12), and the page renders at each update the player sends.
    private void StartVolumeWatch()
    {
        // A watch whose sessions have all expired tells of nothing more (its notices may have been missed), so it is let go and
        // the sessions looked for again.
        if (_volumeWatch is not null)
        {
            if (_volumeWatch.Alive) return;
            StopVolumeWatch();
        }
        if (_media?.CurrentOwner is not { } owner) { StopVolumeWatch(); _volumeLevel = null; _volumeMuted = false; return; }
        if (_volumeWait is not null)
        {
            if (_volumeOwner == owner) return;
            StopVolumeWatch();
        }
        long now = Environment.TickCount64;
        // Opening failed outright (the devices could not be read): tried again when the page renders, once a second at most.
        if (now - _volumeOpenAt < 1000) { _volumeLevel = null; _volumeMuted = false; return; }
        _volumeOpenAt = now;
        _volumeLevel = null; _volumeMuted = false;
        if (PlayerVolume.Open(owner, watch: true) is not { } opened) return;
        _volumeOwner = owner;
        opened.Stale += VolumeSessionsChanged;
        if (opened.HasSessions)
        {
            _volumeWatch = opened;
            opened.Changed += VolumeChanged;
            ReadVolume();
        }
        else _volumeWait = opened;
        // A change that came while the sessions were read, before the handler was in place.
        if (opened.IsStale) VolumeSessionsChanged();
    }

    private void StopVolumeWatch()
    {
        _volumeReadBack?.Stop();
        if (_volumeWait is { } wait)
        {
            wait.Stale -= VolumeSessionsChanged;
            wait.Dispose(); _volumeWait = null;
        }
        if (_volumeWatch is { } watch)
        {
            watch.Changed -= VolumeChanged;
            watch.Stale -= VolumeSessionsChanged;
            watch.Dispose(); _volumeWatch = null;
        }
        _volumeOwner = null;
        // Let go with the page: expanding looks for the sessions at once rather than waiting for the next second.
        _volumeOpenAt = 0;
    }

    // The player's volume for a gesture or the lever: through the watch when it holds the current player's sessions, as it is
    // kept up to date (Stale), otherwise opened for the occasion.
    private IVolumeLevel? PlayerVolumeNow() =>
        _volumeWatch is { } watch && _volumeOwner is { } owner && owner == _media?.CurrentOwner ? new BorrowedVolume(watch) : OpenVolume();

    // Read the level and mute back once a drag settles: a change arriving inside the suppression window is dropped, so the
    // mixer may end on a different level than the one read at the drop. Writes read their own value back and need no wait.
    private void ScheduleVolumeReadBack()
    {
        if (_volumeReadBack is null)
        {
            _volumeReadBack = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher) { Interval = TimeSpan.FromMilliseconds(260) };
            _volumeReadBack.Tick += (_, _) =>
            {
                _volumeReadBack.Stop();
                if (_volumeWatch is null) return;
                // A click inside this wait is not read back: the session would report the mute it had before it.
                if (Environment.TickCount64 < _volumeIgnoreUntil) return;
                ReadVolume();
                if (MusicContent.IsVisible) { PaintVolumeIcon(_volumeMuted ? 0 : _volumeLevel ?? 0); UpdateVolumeLever(); }
            };
        }
        _volumeReadBack.Stop();
        _volumeReadBack.Start();
    }

    // The speaker's hold on the player's sessions, and its lever, let go: the page is folded, the player changed, or the window
    // is taken down. Both are found again when it comes back (StartVolumeWatch at the render, the lever on the next hover).
    private void ReleaseVolume()
    {
        // The drag, if one is on, lets go with the capture this release takes: its handle is let go in the lever's Drop.
        if (_volumeLever is { IsMouseCaptured: true }) _volumeLever.ReleaseMouseCapture();
        else { _volumeHandle?.Dispose(); _volumeHandle = null; _volumeDragging = false; }
        CloseVolumeLever();
        StopVolumeWatch();
    }

    // A session changed its volume or its mute, or started or stopped playing. What the speaker shows is read from the session
    // heard rather than taken from the notice: the player may hold sessions on other devices, whose levels are set apart in the
    // mixer. A drag writes many levels, each told once for every session written: they come as one read, not one each.
    private int _volumeChangePosted;
    private void VolumeChanged()
    {
        if (Interlocked.Exchange(ref _volumeChangePosted, 1) != 0) return;
        Dispatcher.BeginInvoke(() =>
        {
            Volatile.Write(ref _volumeChangePosted, 0);
            if (_volumeWatch is null) return;
            // The pointer is writing the level itself, or has just let go of it: the notices it caused are not read back.
            if (_volumeDragging || _volumeHandle is not null || Environment.TickCount64 < _volumeIgnoreUntil) return;
            // Kept whether or not the page shows, so unfolding it shows the level as it is now.
            ReadVolume();
            if (!MusicContent.IsVisible) return;
            PaintVolumeIcon(_volumeMuted ? 0 : _volumeLevel ?? 0); UpdateVolumeLever();
        });
    }

    // The player opened a session the watch does not hold (its first one, it moved to another device, or it plays from another
    // process), or the playback devices changed: the watch is opened again, so the wheel, the mute and the level shown follow
    // the device the player is heard on now. A drag under way keeps its own handle until it lets go.
    private void VolumeSessionsChanged() => Dispatcher.BeginInvoke(() =>
    {
        if (_volumeWatch is null && _volumeWait is null) return;
        StopVolumeWatch();
        StartVolumeWatch();
        if (_musicVolume is null || !MusicContent.IsVisible) return;
        PaintVolumeIcon(_volumeMuted ? 0 : _volumeLevel ?? 0);
        _musicVolume.IsEnabled = _volumeLevel is not null;
        UpdateVolumeLever();
    });

    // A click on the speaker mutes the player, the next one lifts it: the level itself is never changed, so it comes back as it
    // was, and the system's volume mixer shows the same mute.
    private void ToggleVolumeMute()
    {
        if (_volumeLevel is null) return;
        if (SetMuted(!_volumeMuted) is not { } muted) return;
        _volumeMuted = muted;
        PaintVolumeIcon(muted ? 0 : (_volumeLevel ?? 0)); UpdateVolumeLever();
    }

    // The mute the session holds afterwards, or null when it could not be written. A mute the held session no longer takes (its
    // device has gone) is written once more through a session looked up anew, with the same value asked for.
    private bool? SetMuted(bool muted)
    {
        var held = _volumeHandle ?? _volumeWatch;
        if (held?.TrySetMuted(muted) is { } written) return written;
        // The watch takes no write, so it is let go: the render binds the player's current sessions.
        if (ReferenceEquals(held, _volumeWatch)) StopVolumeWatch();
        using var fresh = OpenVolume();
        return fresh?.TrySetMuted(muted);
    }

    // The level and mute of the session that is playing: the player's own, not the system's. Read when the page comes into
    // view and when a session notifies of a change.
    private void ReadVolume()
    {
        if (_volumeWatch is not null)
        {
            try { _volumeLevel = _volumeWatch.Level; _volumeMuted = _volumeWatch.Muted; return; }
            catch { StopVolumeWatch(); }
        }
        // Waiting for the player's first session: it has no level yet, and is told when it has one.
        if (_volumeWait is not null || _media?.CurrentOwner is not { } owner) { _volumeLevel = null; _volumeMuted = false; return; }
        using var volume = PlayerVolume.Open(owner);
        _volumeLevel = volume?.Level; _volumeMuted = volume?.Muted ?? false;
    }

    // The wheel over the speaker: a step of 3%, written to the session that is playing.
    private void TurnVolume(double delta)
    {
        if (_volumeLevel is not { } current) return;
        WriteVolume(Math.Clamp((float)(current + delta), 0f, 1f));
    }

    // The speaker, redrawn when its third of the level, its size or the look changes.
    private void PaintVolumeIcon(float level, bool force = false)
    {
        int bars = level <= .001 ? 0 : level < .30 ? 1 : level < .70 ? 2 : 3;
        string key = $"{bars}|{_volumeSize}|{_volumeLook.Generation}";
        if (!force && key == _volumeIconKey && _musicVolume?.Content is not null) return;
        _volumeIconKey = key;
        if (_musicVolume is not null && _volumeSize > 0)
            _musicVolume.Content = MusicVisuals.VolumeIcon(level, _volumeSize, UI.Brush(_volumeLook.Secondary), _volumeLook);
    }

    // Resting on the speaker opens a lever above it; leaving both gives the pointer a moment to reach the lever.
    private void ShowVolumeLever(bool open)
    {
        if (_musicVolume is null) return;
        if (open)
        {
            // The lever takes the theme and the accent the page has now: one left from another theme or song is put away and
            // built again.
            bool stale = _volumePopup is not null && (_volumeLeverBuilt.Generation != Look.Generation || !ReferenceEquals(_volumeLeverBuilt.Accent, _musicAccent));
            if (stale) CloseVolumeLever();
            BuildVolumeLever();
            if (_volumePopup is null) return;
            PlaceVolumeLever();
            _volumePopup.PlacementTarget = _musicVolume;
            _volumePopup.IsOpen = true;
            UpdateVolumeLever();
            return;
        }
        var popup = _volumePopup; var target = _musicVolume;
        if (popup is null || !popup.IsOpen) return;
        _ = Task.Delay(180).ContinueWith(_ => Dispatcher.BeginInvoke(() =>
        {
            if (popup.IsOpen && !target.IsMouseOver && !popup.IsMouseOver) popup.IsOpen = false;
        }));
    }

    // The lever put away and its pieces let go, so the next resting on the speaker builds it for the look and the accent the page
    // has then.
    private void CloseVolumeLever()
    {
        if (_volumePopup is { IsOpen: true } popup) popup.IsOpen = false;
        _volumePopup = null; _volumeLever = null; _volumeFill = null; _volumeKnob = null; _volumeText = null;
        _volumeArrow = null; _volumeBubble = null; _volumeStack = null;
    }

    // Above the button, or below it when the button is too near the top of its own screen: the arrow turns to point at it either
    // way. The work area of the screen the panel is on, not the main screen's, as a panel on a second monitor is above or below
    // that screen's top.
    private void PlaceVolumeLever()
    {
        if (_musicVolume is null || _volumeStack is null || _volumeArrow is null || _volumeBubble is null) return;
        _volumeStack.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double workTop = _monitorOriginPx.Y + _screenWork.Y * _pixelsPerDip;
        bool below = _musicVolume.PointToScreen(new Point(0, 0)).Y - _volumeStack.DesiredSize.Height - 28 < workTop;
        if (below == _volumeLeverBelow) return;
        _volumeLeverBelow = below;
        _volumeStack.Children.Clear();
        if (below)
        {
            _volumeArrow.Data = Geometry.Parse("M 0,7 L 10,0 L 20,7 Z");
            _volumeArrow.Margin = new Thickness(0, 0, 0, -1);
            _volumeStack.Children.Add(_volumeArrow); _volumeStack.Children.Add(_volumeBubble);
        }
        else
        {
            _volumeArrow.Data = Geometry.Parse("M 0,0 L 10,7 L 20,0 Z");
            _volumeArrow.Margin = new Thickness(0, -1, 0, 0);
            _volumeStack.Children.Add(_volumeBubble); _volumeStack.Children.Add(_volumeArrow);
        }
    }

    private void BuildVolumeLever()
    {
        if (_volumePopup is not null) return;
        // Built for the look and the accent the page has now, both recorded so a lever left from another is built again rather
        // than keeping the first theme's colors.
        var look = Look;
        _volumeLeverBuilt = (look, _musicAccent, look.Generation);
        // The knob's own radius is left free above and below the rail, so it is never cut by the bubble.
        double top = VolumeKnobSize / 2;
        var lever = new Canvas
        {
            Width = 24, Height = VolumeTrackHeight + VolumeKnobSize, HorizontalAlignment = HorizontalAlignment.Center,
            Cursor = Cursors.Hand, Background = Brushes.Transparent
        };
        var rail = new Border { Width = 5, Height = VolumeTrackHeight, CornerRadius = new CornerRadius(2.5), Background = (Brush)FindResource("PanelSeekRail") };
        Canvas.SetLeft(rail, 9.5); Canvas.SetTop(rail, top); lever.Children.Add(rail);
        _volumeFill = new Border { Width = 5, CornerRadius = new CornerRadius(2.5), Background = _musicAccent };
        Canvas.SetLeft(_volumeFill, 9.5); lever.Children.Add(_volumeFill);
        // Added last, so the knob rides over the fill rather than under it.
        _volumeKnob = new System.Windows.Shapes.Ellipse { Width = VolumeKnobSize, Height = VolumeKnobSize, Fill = (Brush)FindResource("PanelPrimary") };
        Canvas.SetLeft(_volumeKnob, (24 - VolumeKnobSize) / 2); Canvas.SetTop(_volumeKnob, 0); lever.Children.Add(_volumeKnob);
        lever.MouseLeftButtonDown += (_, e) =>
        {
            _volumeHandle = PlayerVolumeNow();
            _volumeDragging = true;
            lever.CaptureMouse(); DragVolume(e);
        };
        lever.MouseMove += (_, e) => { if (lever.IsMouseCaptured) DragVolume(e); };
        // Let go: the notices the writes caused are ignored for a moment, then the level is read once from the sessions, so the
        // speaker shows what they actually hold rather than flickering through the levels the writes passed.
        void Drop()
        {
            lever.ReleaseMouseCapture();
            _volumeHandle?.Dispose(); _volumeHandle = null;
            if (!_volumeDragging) return;
            _volumeDragging = false; _volumeIgnoreUntil = Environment.TickCount64 + 250;
            ReadVolume();
            if (_volumeLevel is { } level) { PaintVolumeIcon(_volumeMuted ? 0 : level); UpdateVolumeLever(); }
            // A change arriving inside the suppression window is dropped: read once more after it ends, in case the mixer
            // settled on a different level than the one just read.
            ScheduleVolumeReadBack();
        }
        lever.MouseLeftButtonUp += (_, _) => Drop();
        lever.LostMouseCapture += (_, _) => Drop();
        _volumeLever = lever;
        _volumeText = new BrowserLabel { FontFamily = UI.TextFont, FontSize = 11, Foreground = UI.Brush(look.Primary), HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center };
        var stack = new StackPanel { Width = 44, VerticalAlignment = VerticalAlignment.Bottom };
        stack.Children.Add(lever); stack.Children.Add(_volumeText);
        var bubble = new Border { Background = (Brush)FindResource("PanelBubble"), CornerRadius = new CornerRadius(10), Padding = new Thickness(0, 10, 0, 8), Child = stack };
        // The bubble's own little arrow, pointing down at the speaker: the same fill, no line of its own, overlapping the bubble's
        // bottom edge so the two read as one shape.
        var arrow = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("M 0,0 L 10,7 L 20,0 Z"), Fill = (Brush)FindResource("PanelBubble"), Width = 20, Height = 7,
            Stretch = Stretch.Fill, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, -1, 0, 0)
        };
        var content = new StackPanel { Width = 44, Background = Brushes.Transparent };
        content.Children.Add(bubble); content.Children.Add(arrow);
        content.MouseLeave += (_, _) => ShowVolumeLever(false);
        _volumeBubble = bubble; _volumeStack = content; _volumeArrow = arrow;
        _volumePopup = new Popup
        {
            Placement = PlacementMode.Custom, PlacementTarget = _musicVolume, StaysOpen = true, AllowsTransparency = true, Child = content
        };
        _volumePopup.CustomPopupPlacementCallback = (popupSize, targetSize, _) =>
        {
            // Centred on the button: above it, or below it when the screen's top leaves no room.
            double x = (targetSize.Width - popupSize.Width) / 2;
            return _volumeLeverBelow
                ? [new CustomPopupPlacement(new Point(x, targetSize.Height + 4), PopupPrimaryAxis.None)]
                : [new CustomPopupPlacement(new Point(x, -popupSize.Height - 4), PopupPrimaryAxis.None)];
        };
        _volumePopup.Opened += (_, _) => UpdateVolumeLever();
    }

    private void DragVolume(MouseEventArgs e)
    {
        if (_volumeLever is null) return;
        double y = Math.Clamp(e.GetPosition(_volumeLever).Y - VolumeKnobSize / 2, 0, VolumeTrackHeight);
        WriteVolume((float)(1 - y / VolumeTrackHeight));
    }

    // The lever's drag: the player's level is written and the level it holds afterwards comes back, so the bar follows the
    // pointer and still shows what the player took rather than what was asked for.
    private void WriteVolume(float level)
    {
        // The sessions the level goes through: the drag's own handle, the watch's, or one opened for this write alone.
        PlayerVolume? opened = null;
        IVolumeLevel? device = _volumeHandle ?? _volumeWatch;
        if (device is null) { opened = OpenVolume(); device = opened; }
        if (device is null) return;
        try
        {
            // Turning the level up or down also lifts a mute, as the system's own mixer does; one that is already off is not
            // written again, so a turn costs one write rather than two.
            bool muted = _volumeMuted;
            if (muted && device.TrySetMuted(false) is { } stillMuted) muted = stillMuted;
            float? written = device.TrySetLevel(level);
            if (written is null)
            {
                // The session no longer answers: its device has gone, and the watch would hold it until the next render lets it
                // go. A session looked up anew writes through the one playing now; a drag keeps it, so its later moves are
                // written without another lookup.
                StopVolumeWatch();
                opened?.Dispose(); opened = null;
                var fresh = OpenVolume();
                if (fresh is null) return;
                // The mute lifted above was lifted on that same dead session: this one is lifted too, and its own answer is what
                // the speaker shows, so a turn that lands here comes out audible and is not reported as muted.
                if (fresh.TrySetMuted(false) is { } freshMuted) muted = freshMuted;
                written = fresh.TrySetLevel(level);
                if (_volumeDragging) { _volumeHandle?.Dispose(); _volumeHandle = fresh; }
                else fresh.Dispose();
                if (written is null) return;
            }
            if (written is not { } held) return;
            _volumeMuted = muted; _volumeLevel = held;
            PaintVolumeIcon(muted ? 0 : held); UpdateVolumeLever();
        }
        finally { opened?.Dispose(); }
    }

    // The player's sessions as they are now, on whichever device it plays to; null when it has none to adjust.
    private PlayerVolume? OpenVolume() => _media?.CurrentOwner is { } owner ? PlayerVolume.Open(owner) : null;

    private void UpdateVolumeLever()
    {
        if (_volumeFill is null || _volumeKnob is null || _volumeText is null) return;
        float level = Math.Clamp(_volumeLevel ?? 0, 0f, 1f);
        double top = VolumeKnobSize / 2, filled = Math.Round(level * VolumeTrackHeight), height = Math.Max(1, filled);
        _volumeFill.Height = height;
        Canvas.SetTop(_volumeFill, top + VolumeTrackHeight - height);
        Canvas.SetTop(_volumeKnob, Math.Clamp(top + VolumeTrackHeight - filled - VolumeKnobSize / 2, 0, VolumeTrackHeight));
        _volumeText.Text = $"{Math.Round(level * 100)}%";
    }

    private double MusicEqualizerWidth(MusicMetrics c) => MusicTitleFit.EqualizerWidth(c.Equalizer, Settings.MusicEqualizerBars);
    // The open page's title: one MusicMarquee, the collapsed row's, so a title that does not fit its room scrolls the same way. Its
    // name for screen readers is the whole title; a tooltip shows it whole while it overhangs.
    private MusicMarquee PageTitle(MediaTrack track, MusicMetrics c, bool center, bool merge)
    {
        string head = track.Title, tail = "";
        if (merge && track.Artist.Length > 0)
        {
            if (Settings.MusicCaptionOrder == MusicCaptionOrder.ArtistTitle) { head = track.Artist; tail = " · " + track.Title; }
            else tail = " · " + track.Artist;
        }
        var title = new MusicMarquee { Text = head, Tail = tail, AccessibleName = MusicTitleFit.ReadAs(head, tail), TailFontSize = c.Artist, TailForeground = UI.Brush(Look.Secondary), FontSize = c.Title,
            FontWeight = FontWeights.SemiBold, Height = c.TitleLine, CenterWhenFits = center, EdgeWidth = Math.Max(MusicMarquee.Edge, Math.Round(c.Title * .6)), Backdrop = MarqueeBackdrop(compact: false), InkFade = MarqueeInkFade(compact: false) };
        AutomationProperties.SetName(title, MusicTitleFit.ReadAs(head, tail));
        ShowCutText(title, head + tail);
        _musicTitle = title; UpdateLyricScrolling();
        return title;
    }
    // The upper part in the column layout (MusicLayout.Columns): the cover above the titles when the column is tall enough for it,
    // beside them when it is not, and the lyrics or the message right of a divider, in a column of their own. The current lyric is
    // larger and in its own color, the others dim, so the lyrics do not read as more titles. Without a lyrics column the titles are
    // centred across the width, and a message that comes later (ShowMusicError) appears below them. Without the cover the
    // equalizer is under the titles, in the middle of their column, where the height holds it. With the cover, or in a part too
    // short for that, it stands at the upper part's top right corner, as in the one-column layout, and what would run under it
    // keeps clear of it: a lyric line at its height ends before it, and a title at its height leaves its width free at both ends
    // (or at the right, read from the left). The page with neither the cover nor the lyrics is drawn here too, as the titles
    // alone.
    private void MusicColumns(Grid body, MusicLayout layout, MediaTrack track, bool lyricColumn, bool hasLyrics, bool synchronized, bool playerLyrics,
        string message, string lyricsStatus, bool rise, bool lyricsArrive)
    {
        var c = layout.Metrics;
        var columns = layout.Columns(lyricColumn, Settings.MusicPageCover, lyricColumn ? _musicInfoShare : null);
        // Where the equalizer stands at the top right, and the room it and its gap take of a line that reaches it.
        double barsWidth = MusicEqualizerWidth(c), barsTop = (c.TitleLine - c.Equalizer) / 2, barsRoom = MusicTitleFit.CenteredInset(barsWidth);
        bool MeetsBars(double top, double height) => !columns.EqualizerBelow && top < barsTop + c.Equalizer + 2 && top + height > barsTop - 2;
        var upper = new Grid { Height = columns.Height, VerticalAlignment = VerticalAlignment.Top };
        body.Children.Add(upper);
        _musicSplitInfo = null; _musicSplitLyrics = null; _musicSplitGrip = null; _musicSplitBarsClear = 0; _musicSplitTitles = null;
        _musicSplitCover = (columns.Cover, columns.SideCover);
        // The cover stands above the titles, or beside them in a part too short for that (MusicLayout.Columns sizes it and says
        // which); the divider and the lyrics' column stay where they are, and beside the cover the titles take the room it
        // leaves of the information column.
        double artSize = columns.Cover, sideArt = columns.SideCover;
        bool beside = sideArt > 0, coverAbove = artSize > 0;
        var info = new StackPanel { Width = columns.InfoWidth, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
        FrameworkElement Art(double size, bool over)
        {
            var art = MusicVisuals.Cover(_mediaCover, size, layout.CoverRadius, outlined: true, look: Look, under: CoverUnder);
            art.HorizontalAlignment = over ? HorizontalAlignment.Center : HorizontalAlignment.Left;
            art.VerticalAlignment = over ? VerticalAlignment.Top : VerticalAlignment.Center;
            if (over) art.Margin = new Thickness(0, 0, 0, c.MiddleGap);
            AutomationProperties.SetName(art, Loc.T("专辑封面", "Album cover"));
            AttachCoverFocus(art);
            FadeCover(art);
            return art;
        }
        if (coverAbove) info.Children.Add(Art(artSize, over: true));
        // The titles are centred under the cover, or across the width without one; with the cover moved beside them they read
        // from the left.
        var titles = new StackPanel();
        var title = PageTitle(track, c, center: !beside, merge: false); titles.Children.Add(title);
        // An album on its way keeps its line, empty (AlbumPending), so the titles do not move when it comes.
        bool keepAlbum = columns.ShowAlbum && AlbumPending(track);
        var details = (columns.ShowAlbum ? new[] { (Text: track.Artist, Color: Look.Secondary, Keep: false), (Text: track.Album, Color: Look.Tertiary, Keep: keepAlbum) }
            : [(Text: string.Join(" · ", new[] { track.Artist, track.Album }.Where(text => text.Length > 0)), Color: Look.Secondary, Keep: false)])
            .Where(detail => detail.Text.Length > 0 || detail.Keep).ToList();
        foreach (var (text, color, _) in details)
        {
            var line = UI.Fixed(text, c.Artist, c.ArtistLine, color); line.TextAlignment = beside ? TextAlignment.Left : TextAlignment.Center;
            ShowCutText(line, text); titles.Children.Add(line);
        }
        _musicEqualizer = new MusicEqualizer { Bars = Settings.MusicEqualizerBars, Width = barsWidth, Height = c.Equalizer, Color = EqualizerColor };
        if (columns.EqualizerBelow)
        {
            _musicEqualizer.HorizontalAlignment = HorizontalAlignment.Center; _musicEqualizer.Margin = new Thickness(0, columns.EqualizerGap, 0, 0);
            titles.Children.Add(_musicEqualizer);
        }
        else
        {
            _musicEqualizer.HorizontalAlignment = HorizontalAlignment.Right; _musicEqualizer.VerticalAlignment = VerticalAlignment.Top;
            _musicEqualizer.Margin = new Thickness(0, barsTop, 0, 0);
        }
        // Without a lyrics column the titles reach the page's right edge, where the equalizer is: the title's top follows from
        // what stands in the column, which is centred in the upper part's height.
        double over = coverAbove ? artSize + c.MiddleGap : 0;
        double titleTop = (columns.Height - over - c.TitleLine - details.Count * c.ArtistLine) / 2 + over;
        bool titleMeetsBars = !lyricColumn && MeetsBars(titleTop, c.TitleLine);
        if (titleMeetsBars && !beside) title.Margin = new Thickness(barsRoom, 0, barsRoom, 0);
        if (beside)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(Art(sideArt, over: false));
            _musicSplitTitlesTrim = sideArt + c.MiddleGap + (titleMeetsBars ? barsRoom : 0);
            titles.Width = Math.Max(0, columns.InfoWidth - _musicSplitTitlesTrim); _musicSplitTitles = titles;
            titles.Margin = new Thickness(c.MiddleGap, 0, 0, 0);
            titles.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(titles); info.Children.Add(row);
        }
        else info.Children.Add(titles);
        upper.Children.Add(info); _musicSplitInfo = info;
        if (!columns.EqualizerBelow) upper.Children.Add(_musicEqualizer);
        if (rise) RiseIn(info);
        var middle = new Grid { VerticalAlignment = VerticalAlignment.Center }; _musicInfo = middle;
        _musicMessage = UI.Fixed(message, c.Lyric, c.LyricLine, Look.Tertiary); ShowCutText(_musicMessage, message);
        _musicMessage.Visibility = message.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (!lyricColumn)
        {
            // The gap is the message's own, so it takes no room while there is none: the titles fill the part's height with the
            // cover, and a gap kept for a message that is not there pushed the cover past the part's top.
            _musicMessage.TextAlignment = beside ? TextAlignment.Left : TextAlignment.Center; _musicMessage.Margin = new Thickness(0, c.MiddleGap, 0, 0);
            middle.Children.Add(_musicMessage); info.Children.Add(middle); return;
        }
        double inset = Math.Min(c.MiddleGap, columns.Height / 4);
        // Drag grip between the player column and the lyrics; the thin line is the visible divider.
        upper.Children.Add(MusicLyricsSplitGrip(layout, columns, inset, Settings.MusicPageCover));
        // When the equalizer sits at the upper-right, untimed lyrics and the lookup's status end before its bars. Timed lyrics
        // have the whole width: only their lines and rows level with the bars keep clear of them (BuildTimedLyrics), and so
        // does a message that is.
        bool timed = hasLyrics && synchronized;
        _musicSplitBarsClear = columns.EqualizerBelow || timed ? 0 : barsRoom;
        if (timed && MeetsBars((columns.Height - c.LyricLine) / 2, c.LyricLine)) _musicMessage.Margin = new Thickness(0, 0, barsRoom, 0);
        middle.HorizontalAlignment = HorizontalAlignment.Left;
        middle.Width = Math.Max(0, columns.LyricsWidth - _musicSplitBarsClear);
        middle.Margin = new Thickness(columns.LyricsX, 0, 0, 0);
        upper.Children.Add(middle); _musicSplitLyrics = middle;
        var lyricsVisibility = message.Length > 0 ? Visibility.Collapsed : Visibility.Visible;
        if (timed)
        {
            middle.Children.Add(BuildTimedLyrics(c, columns.CurrentLyric, columns.CurrentLine, columns.WrapLines, columns.Height, TextAlignment.Left, lyricsVisibility,
                columns.Height, (top, height) => !columns.EqualizerBelow && top < barsTop + c.Equalizer && top + height > barsTop, barsRoom));
        }
        else if (hasLyrics)
        {
            var text = UI.Line(_lyrics.Instrumental && _lyrics.Lines.Count == 0 ? "♪" : string.Join("\n", _lyrics.Lines.Select(line => line.Text)), c.Lyric, Look.Secondary);
            text.TextWrapping = TextWrapping.Wrap; text.LineHeight = c.LyricLine; text.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
            var lyrics = new ScrollViewer { Content = text, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalAlignment = VerticalAlignment.Center, Height = Math.Max(1, Math.Floor(columns.Height / c.LyricLine)) * c.LyricLine, CanContentScroll = false, Visibility = lyricsVisibility };
            AutomationProperties.SetName(lyrics, Loc.T("歌词", "Lyrics")); middle.Children.Add(lyrics);
        }
        else if (lyricsStatus.Length > 0)
        {
            var status = LyricsStatusBlock(lyricsStatus, c.Lyric, c.LyricLine, center: false);
            status.Visibility = lyricsVisibility;
            middle.Children.Add(status);
        }
        middle.Children.Add(_musicMessage);
        if (lyricsArrive) { var fade = Soft.Fade(0, 1, Soft.Move, Soft.Follow); fade.FillBehavior = System.Windows.Media.Animation.FillBehavior.Stop; middle.BeginAnimation(OpacityProperty, fade); }
    }
    // The page suppresses tooltips. A line cut off by its ellipsis (an artist, a long message) still shows its whole
    // text on hover. A later text goes in ToolTip alone: whether it is cut is checked when the tooltip would open.
    // The scrolling title does the same while it overhangs its room.
    private static void ShowCutText(MusicMarquee title, string text)
    {
        title.SetValue(SuppressToolTipsProperty, false);
        title.ToolTip = text.Length > 0 ? text : null;
        title.ToolTipOpening += (_, e) => { if (!title.Overflows) e.Handled = true; };
    }
    private static void ShowCutText(TextBlock block, string text)
    {
        block.SetValue(SuppressToolTipsProperty, false);
        block.ToolTip = text.Length > 0 ? text : null;
        block.ToolTipOpening += (_, e) => { if (!UI.IsCut(block)) e.Handled = true; };
    }
    private async Task CyclePlaybackMode(MediaTrack track)
    {
        if (_commandBusy || _mediaTrack?.Id != track.Id || _media is null) return;
        _commandBusy = true;
        try
        {
            var next = MusicPlaybackModes.Next(_mediaTrack);
            if (!await _media.SetPlaybackModeAsync(track.Id, next)) ShowMusicError(Loc.T("播放器未接受此操作，请在原应用中重试。", "The player did not accept this action. Try again in the player."));
            await _media.RefreshAsync();
        }
        finally { _commandBusy = false; }
    }
    private void EnableAppleMusicControl()
    {
        if (_media is not { AppleMusicFullControl: false } media) return;
        var dialog = new AppleMusicControlWindow(Settings.Theme) { Owner = this };
        if (dialog.ShowModal() != true || _media != media) return;
        media.EnableAppleMusicFullControl();
        _musicRenderKey = ""; if (IsMusicPage) RenderMusic();
    }
    // The button beside the controls does what the settings' switch does: after the explanation, the switch is on and KuGou
    // restarts with full control. A failure turns the switch off again and stays in the music page's message line.
    private async Task EnableKugouControl()
    {
        if (_media is not { RestartingKugou: false } media || new KugouControlWindow(Settings.Theme) { Owner = this }.ShowModal() != true
            || _media != media || media.RestartingKugou) return;
        var pending = media.EnableKugouFullControlAsync();
        _musicRenderKey = ""; if (IsMusicPage) RenderMusic();
        if (await pending is null) SetKugouFullControl(true);
        if (_media != media) return;
        await media.RefreshAsync(); _musicRenderKey = ""; if (IsMusicPage) RenderMusic();
    }
    private void SetKugouFullControl(bool on)
    {
        if (Settings.KugouFullControl == on) return;
        var settings = Settings.Copy(); settings.KugouFullControl = on; _app.UpdateSettingsFor(Profile, settings);
    }
    private async Task EnableNeteaseControl()
    {
        if (_media?.CanEnableFullControl != true || _media.RestartingNetease) return;
        var dialog = new NeteaseControlWindow(Settings.Theme) { Owner = this };
        if (dialog.ShowModal() != true) return;
        var media = _media;
        var pending = media.EnableFullControlAsync();
        _musicRenderKey = ""; if (IsMusicPage) RenderMusic();
        bool succeeded = await pending;
        if (_media != media) return;
        await media.RefreshAsync(); _musicRenderKey = ""; if (IsMusicPage) RenderMusic();
        if (!succeeded) ShowMusicError(media.Error ?? Loc.T("未能启用完整控制，请重试。", "Full control could not be enabled. Try again."));
    }

    private async Task RunMediaCommand(MediaTrack track, MediaCommand command)
    {
        if (_commandBusy || _mediaTrack?.Id != track.Id) return;
        _commandBusy = true;
        try { if (_media is not null && !await _media.CommandAsync(track, command)) ShowMusicError(Loc.T("播放器未接受此操作，请在原应用中重试。", "The player did not accept this action. Try again in the player.")); }
        finally { _commandBusy = false; }
    }
    private void BeginSeek(Slider seek)
    {
        if (seek != _musicSeek || _mediaTrack is not { CanSeek: true, HasTimeline: true }) return;
        if (!_seeking) { _seeking = true; _seekTrack = _mediaTrack; }
        // A new drag looks at lines again, even when it starts right after the previous seek was let go over the bar.
        _seekPreviewMuted = false;
        if (seek is MusicSeekSlider musicSeek) musicSeek.Seeking = true;
        UpdateSeekLabels(seek.Value);
    }
    private async Task CommitSeek()
    {
        if (!_seeking || _musicSeek is null) return;
        var track = _seekTrack; double value = _musicSeek.Value; _seeking = false; _seekTrack = null;
        if (_musicSeek is MusicSeekSlider musicSeek) musicSeek.Seeking = false;
        var media = _media;
        bool same = track is not null && track.Id == _mediaTrack?.Id && SameMediaSong(track, _mediaTrack);
        // The target leads before the look ends: the lyrics stay on the line they were looking at and play on from there, rather
        // than dropping back to where the player still reports for a frame.
        var request = same && media is not null ? _seekPreview.Begin(track!, value, DateTimeOffset.UtcNow) : null;
        ClearSeekPreview(instant: false);
        // The pointer is still over the bar: the lyrics follow the song from here rather than looking at lines under it, until
        // the pointer moves along the bar again.
        _seekPreviewMuted = true; _seekPreviewMutedX = Mouse.GetPosition(_musicSeek).X;
        if (_musicSeek.IsMouseCaptured) _musicSeek.ReleaseMouseCapture();
        if (request is not null && track is not null && media is not null)
        {
            UpdateMusicPosition();
            if (!await media.SeekAsync(track, value) && _seekPreview.Cancel(request))
            {
                UpdateMusicPosition();
                ShowMusicError(Loc.T("播放器未接受进度调整。", "The player did not accept the new position."));
            }
        }
        if (IsMusicPage) RenderMusic();
    }
    private static bool SameMediaSong(MediaTrack first, MediaTrack second) => MediaRouting.SameSong(first, second) &&
        (string.IsNullOrEmpty(first.SongId) || string.IsNullOrEmpty(second.SongId) || first.SongId == second.SongId);
    private void ShowMusicError(string error)
    {
        if (_musicMessage is null) return;
        _musicMessage.Text = error; _musicMessage.ToolTip = error; _musicMessage.Visibility = Visibility.Visible;
        if (_musicInfo is not null) foreach (UIElement child in _musicInfo.Children) child.Visibility = ReferenceEquals(child, _musicMessage) ? Visibility.Visible : Visibility.Collapsed;
    }
    private static string MusicTime(TimeSpan time) => MusicSeekSlider.FormatTime(time);
    // The pointer over the progress bar: the lyric line its time falls in is shown in the lyrics, lit in the accent so it reads
    // as a look rather than the song having moved there. Only a new line lays the lyrics out again; a move within one changes
    // nothing.
    private void PreviewSeekLyric(Slider seek)
    {
        // The seek just let go holds the song: a pointer that stays put does not look at lines, but one that moves along the bar
        // is looking again.
        if (_seekPreviewMuted && Math.Abs(Mouse.GetPosition(seek).X - _seekPreviewMutedX) < 4) return;
        _seekPreviewMuted = false;
        if (seek is not MusicSeekSlider slider || _mediaTrack is not { HasTimeline: true } track || !_lyrics.Synced || _lyrics.Lines.Count == 0)
        { ClearSeekPreview(); return; }
        double fraction = slider.Seeking ? slider.Value : Math.Clamp(Mouse.GetPosition(slider).X / Math.Max(1, slider.ActualWidth), 0, 1);
        // The bar counts inside the clip, which is the frame the lyrics are read in too: the line and the shift come from one place.
        double seconds = track.Duration.TotalSeconds * fraction;
        int index = _lyrics.IndexAt(track, seconds);
        if (index < 0) { ClearSeekPreview(); return; }
        if (index != _seekPreviewIndex)
        {
            _seekPreviewIndex = index; _seekPreviewAt = seconds;
            UpdateMusicPosition();
            return;
        }
        // The same line still follows the pointer, so each moment of it reads a little further; a step this small is not worth
        // laying it out again.
        if (_seekPreviewAt is { } last && Math.Abs(seconds - last) < .05) return;
        _seekPreviewAt = seconds;
        UpdateMusicPosition();
    }

    // The pointer left the bar: the lyrics go back to the line playing, at once, so the look does not read as a move of the song.
    // A seek that was let go is a real move instead: its line slides in as any new line does.
    private void ClearSeekPreview(bool instant = true)
    {
        if (_seekPreviewAt is null) return;
        _seekPreviewAt = null; _seekPreviewIndex = -1;
        if (instant) _lyricShown = "";
        UpdateMusicPosition();
    }
    private void UpdateSeekLabels(double fraction)
    {
        if (_mediaTrack is not { HasTimeline: true } track || _musicElapsed is null || _musicDuration is null) return;
        var position = TimeSpan.FromSeconds(track.Duration.TotalSeconds * fraction);
        int elapsedSec = (int)Math.Max(0, position.TotalSeconds);
        int durationSec = (int)Math.Max(0, track.Duration.TotalSeconds);
        if (elapsedSec != _lastElapsedSec)
        {
            _lastElapsedSec = elapsedSec;
            _musicElapsed.Text = MusicTime(position);
            AutomationProperties.SetName(_musicElapsed, Loc.T("已播放 ", "Elapsed ") + _musicElapsed.Text);
        }
        if (durationSec != _lastDurationSec)
        {
            _lastDurationSec = durationSec;
            _musicDuration.Text = MusicTime(track.Duration);
            AutomationProperties.SetName(_musicDuration, Loc.T("总时长 ", "Duration ") + _musicDuration.Text);
        }
    }
    // The seek bar takes the position, four times a second. While the bars or the lyric's sweep move on every frame, it takes it
    // in a frame of its own, right after the one under way: WPF hands a layered window one changed rectangle per frame, and when
    // the changes of a frame lie far apart (the bar along the page's bottom, the lyric and the bars at its top right; more than
    // 50000 pixels between them, which they are at any scale above 100 percent) that rectangle is the whole window, as wide as
    // the monitor. Four such frames a second cost the render thread more than the other fifty-six together (2026-12-11).
    private bool _seekMovePending;
    // When a frame last moved the page's bars or its lyric's sweep, and when the seek bar last took the position (Environment.TickCount64).
    private long _pageFrameTick, _seekSetTick;
    private double _seekMoveTo;
    private void MoveSeek(double value)
    {
        // Only while the page's own frames run and the bar was brought up to date a moment ago: a panel that has just opened shows
        // the position in its first frame.
        long tick = Environment.TickCount64;
        if (tick - _pageFrameTick > 100 || tick - _seekSetTick > 1000) { SetSeek(value); return; }
        _seekMoveTo = value;
        if (_seekMovePending) return;
        _seekMovePending = true;
        // Below Render: the frame the bars and the sweep have just changed is sent first.
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
        {
            _seekMovePending = false;
            if (_expanded && IsMusicPage && !_seeking && _musicSeek is not null) SetSeek(_seekMoveTo);
        });
    }
    private void SetSeek(double value)
    {
        if (_musicSeek is null) return;
        _seekSetTick = Environment.TickCount64;
        _updatingSeek = true; _musicSeek.Value = value; _updatingSeek = false;
        UpdateSeekLabels(_musicSeek.Value);
    }
    private void UpdateMusicPosition()
    {
        if (_mediaTrack is not { } track || track.State == MediaState.Stopped) { MusicIndicator.Visibility = Visibility.Collapsed; return; }
        var now = DateTimeOffset.UtcNow;
        var position = _seekPreview.Position(track, now);
        // The expanded page's controls stay in the tree while collapsed; they are brought up to date when the panel opens.
        bool page = _expanded && IsMusicPage;
#if MEM_BENCH
        if ((MemBench.Hold & 8) == 0)
#endif
        if (page && !_seeking && _musicSeek is not null) MoveSeek(track.Duration > TimeSpan.Zero ? position.TotalSeconds / track.Duration.TotalSeconds : 0);
        // How far the current line is sung (Karaoke): the lyric area lights each character up as it is sung, sweeping through
        // them, in the open page's line and in the collapsed row's middle text.
        // While the pointer rests on the progress bar, the lyrics show the line at its time rather than the one playing: a look
        // at the song, with no sweep and no move, as no line has changed.
        var preview = _seekPreviewAt;
        var (words, sweep) = preview is { } at
            ? _lyrics.Karaoke(track, TimeSpan.FromSeconds(at), null, Settings.MusicSimulatedKaraoke)
            : _lyrics.Karaoke(track, position, _lyricHold, Settings.MusicSimulatedKaraoke);
        _karaokeWords = words;
        string currentLine;
        if (page && _lyricCurrent is not null)
        {
            // The current line and as many lines before and after it as the window has; before the timeline comes they stand at
            // the song's start (LyricsAwaitTimeline, in CurrentLyricWindow). A seek's target leads, as the bar's position does,
            // until the player reports where it is.
            var window = preview is { } seen
                ? _lyrics.Around(track, TimeSpan.FromSeconds(seen), _lyricBefore.Count, _lyricAfter.Count)
                : CurrentLyricWindow(track, position, _lyricBefore.Count, _lyricAfter.Count);
            currentLine = window.Current;
            // A look under the pointer rests at its own time: the sweep does not run on from there as a playing line's does.
#if MEM_BENCH
            if ((MemBench.Hold & 16) == 0)
#endif
            UpdateTimedLyrics(window.Current, window.Before, window.After, words, preview is null ? Animated(sweep) : sweep with { Rate = 0 });
        }
        else currentLine = CurrentLyrics(track).Current;
        // While a track change's title shows in the lyric's place (_trackInPart), the line waits; the row is built again when it ends.
#if MEM_BENCH
        if ((MemBench.Hold & 32) != 0 && _expanded) return;
#endif
        if (CompactLyrics && !_trackInPart && !PausedHides(PausedMusicHide.Text) && _compactLyric != currentLine)
        {
            _compactLyric = currentLine;
            // A new line scrolls again, also a line that comes back later in the song.
            _compactTitleRested = null;
            string compactText = CompactLyricText(track, currentLine);
            // A lyric that follows its line computes its exact wanted width first: if the width slot didn't change we
            // update _compactMarquee.Text in place; if it changed we resize directly via FitCompactToContent so the row
            // is rebuilt once at the new width instead of twice (once at the old width, then again at the new width).
            if (_compactMarquee is not null && !CompactColumnMode)
            {
                if (!TextFollowsLength)
                {
                    _compactMarquee.Text = compactText;
                }
                else if (_compactFollowSpec.Ready)
                {
                    var f = _compactFollowSpec;
                    double textWidth = LyricRoomWidth(compactText, _compactMarquee.FontSize);
                    double newSlot = f.HasQuotaStrip && textWidth > 0
                        ? CompactMusicLayout.MeasuredTextSlot(textWidth)
                        : CompactMusicLayout.FollowSlot(textWidth, f.Scale);
                    double natural = CompactMusicLayout.NaturalWidth(f.Scale, f.Media, f.SteadyRings, true, f.FixedFace, f.StripWidth, f.Dpi, f.Equalizer, f.Bars, f.ShowCover, f.RingDiameter, newSlot, f.RingsWidth);
                    double newWanted = CompactMusicLayout.FollowWidth(natural, f.SteadyWanted, FollowContentLimit(Collapsed));
                    if (Math.Abs(newWanted - _compactWanted) <= .5 && (!f.HasQuotaStrip || Math.Abs(newSlot - _compactTextSlot) <= .5))
                    {
                        _compactTextSlot = newSlot;
                        _compactMarquee.Text = compactText;
                    }
                    else
                    {
                        _compactWanted = newWanted;
                        var before = Collapsed.Surface;
                        FitCompactToContent();
                        // If FitCompactToContent did not change the surface (e.g. NoticeHoldsWidth or clamped), keep the row and update text in place.
                        if (Equals(Collapsed.Surface, before) && _compactMarquee is not null)
                        {
                            _compactTextSlot = newSlot;
                            _compactMarquee.Text = compactText;
                        }
                    }
                }
                else { RenderCompact(); FitCompactToContent(); }
            }
            else { RenderCompact(); if (TextFollowsLength) FitCompactToContent(); }
        }
        // The collapsed row's lyric lights each character up as it is sung (Karaoke), like the page's line; a row
        // showing anything else (its title, an instrumental's caption) stays whole and fades nothing.
        bool compactKaraoke = CompactLyrics && !PausedHides(PausedMusicHide.Text)
            && CompactLyricText(track, currentLine) == currentLine
            && _compactMarquee is not null && _compactMarquee.Text == currentLine;
        _karaokeCompact = compactKaraoke && words is not null;
        if (_compactMarquee is not null) _compactMarquee.Karaoke(compactKaraoke ? words : null, compactKaraoke ? Animated(sweep) : default);
        // The player reports four times a second; the highlight must cross a character in between. Drive the sweep on
        // display frames from the position the player gave (extrapolated continuously by MediaTrack.Position), easing to it.
        // Only start when something on screen will take the frames and the sweep still needs to move.
        var targetMarquee = page ? _lyricCurrent : (_karaokeCompact ? _compactMarquee : null);
        if (Animates && track.State == MediaState.Playing && targetMarquee is not null && words is not null && MusicPresentationVisible
            && (sweep.Rate > 0 || !targetMarquee.SweepSettled))
        { _karaokePage = page; RowFrames.Start(this, KaraokeFrame, page ? PageKaraokeRate : RowKaraokeRate); }
        MusicIndicator.Visibility = !_expanded && EffectiveStyle == CompactStyle.Line && Settings.MusicIndicatorProgress && track.State != MediaState.Stopped && track.HasTimeline ? Visibility.Visible : Visibility.Collapsed;
        // Hidden, the bar keeps its last length: setting it four times a second laid the island out again for nothing.
        if (MusicIndicator.Visibility != Visibility.Visible) return;
        // The progress runs along the indicator's own length, whatever length is set.
        double length = double.IsFinite(Collapsed.Surface.Width) ? Math.Max(0, Collapsed.Surface.Width) : 0;
        double progress = track.HasTimeline && track.Duration > TimeSpan.Zero ? Math.Clamp(position.TotalSeconds / track.Duration.TotalSeconds, 0, 1) : 0;
        if (_frame.Across) MusicIndicator.Height = length * progress; else MusicIndicator.Width = length * progress;
    }
    // The sweep as the lyric area draws it: without the app's animations it steps on the player's reports alone, with no
    // frames of its own carrying it between them.
    private LyricSweep Animated(LyricSweep sweep) => Animates ? sweep : sweep with { Rate = 0 };
    // One frame of the karaoke sweep, on the row clock (RowFrames). The player reports only four times a second, but
    // MediaTrack.Position keeps extrapolating from the reported anchor, so sampling it per frame gives a continuous target.
    // It stops on its own once the line finishes sweeping (or during interludes); the 250 ms tick restarts it when the next
    // word or line starts.
    // The sweep moves as often as the memory mode sets, on the open page (MemoryPlan.PageKaraokeFrames: 30, 60, 60) and in the
    // collapsed row (RowKaraokeFrames: 15, 30, 60). The collapsed lyric repaints only the band the edge crossed since its last
    // frame (MusicMarquee.PaintKaraokeBand), and none when the edge moved less than a quarter pixel; the page's line only moves its
    // sweep's brush. 15 a second at first, then 10 (2026-12-08); the user chose 30 collapsed and 60 open (2026-12-10), which the
    // balanced mode keeps.
    private static readonly Func<MemoryPlan, int> PageKaraokeRate = static plan => plan.PageKaraokeFrames, RowKaraokeRate = static plan => plan.RowKaraokeFrames;
    private bool KaraokeFrame(double now)
    {
        if (_mediaTrack is not { } track || track.State != MediaState.Playing || !Animates || !MusicPresentationVisible) return false;
        // Under the pointer the lines are a still look at another time: nothing in them is sung, so no frames are spent on them.
        if (_seekPreviewAt is not null) return false;
        bool page = _expanded && IsMusicPage;
        var target = page ? _lyricCurrent : (_karaokeCompact ? _compactMarquee : null);
        // Nothing on screen would take this sample: stop the frame loop instead of burning frames on a hidden
        // or non-lyric row. The 250 ms position tick starts it again when a target becomes visible.
        if (target is null) return false;
        // The panel opened or closed while the sweep moved: carry on at the rate of the lyric now on show.
        if (page != _karaokePage) { _karaokePage = page; RowFrames.Start(this, KaraokeFrame, page ? PageKaraokeRate : RowKaraokeRate); }
        // A tick that comes right after the last one (a late tick and the one on time) moves nothing anyone would see.
        if (now - _karaokeFrameAt < .008) return true;
        _karaokeFrameAt = now;
        var (words, sweep) = _lyrics.Karaoke(track, _seekPreview.Position(track, DateTimeOffset.UtcNow), _lyricHold, Settings.MusicSimulatedKaraoke);
        // The next line started between position updates (TickMusic, at most four a second): move the lines on now. Its words
        // handed to the line still on show lit that line again from its first character until the update came.
        if (!ReferenceEquals(words, _karaokeWords)) { UpdateMusicPosition(); return words is not null; }
        if (words is null) return false;
#if MEM_BENCH
        if (page && (MemBench.Hold & 2) != 0) return true;
#endif
        if (page) _pageFrameTick = Environment.TickCount64;
        target.Karaoke(words, sweep);
        // Stop once the sweep rests at the end of a word/line (Rate == 0 and eased target reached).
        return sweep.Rate > 0 || !target.SweepSettled;
    }
    private (string Previous, string Current, string Next) CurrentLyrics(MediaTrack track)
    {
        if (!NeedsLyrics || track.State == MediaState.Stopped) return ("", "", "");
        if (track.IsQqMusic && _lyrics.Lines.Count == 0 && !_lyrics.Instrumental) return ("", track.CurrentLyric ?? "", "");
        return _lyrics.At(track, DateTimeOffset.UtcNow, _lyricHold);
    }
    // The collapsed middle text's room follows the length of what it shows: the lyric's with MusicLyricAutoWidth, the title's with
    // MusicTitleAutoWidth, each only while it is the chosen middle text. Only with auto width, and not for a notch on a side edge,
    // whose text runs across the column.
    private bool TextFollowsLength => Settings.MusicText switch
    {
        CompactMusicText.Lyrics => Settings.MusicLyricAutoWidth,
        CompactMusicText.Title => Settings.MusicTitleAutoWidth,
        _ => false
    } && Settings.CompactAutoWidth(EffectiveStyle) && !CompactColumnMode;
    // The drawn width of a collapsed line, in the face and size MusicMarquee draws it with.
    private double CompactTextWidth(string text, double size) => text.Length == 0 ? 0
        : CompactText.Width(text, Fonts.Face(UiFontRole.Panel, FontWeights.Normal), size, VisualTreeHelper.GetDpi(this).PixelsPerDip);
    // The width the lyric's room is made for: the line's own, or, for a line that a longer one replaces within BriefLine
    // seconds, the room the surface already has, up to what that next line needs. The surface followed every line, so a short
    // line between two longer ones (or the note shown for a pause) drew it in and, a moment later, out again; now it stays
    // for that moment and goes straight to the width of the line after. Decided once, when the line comes on show.
    private const double BriefLine = 3;
    private (string Text, double Size) _lyricRoomFor;
    private double _lyricRoom;
    private double LyricRoomWidth(string text, double size)
    {
        double own = CompactTextWidth(text, size);
        if (_lyricRoomFor == (text, size)) return Math.Max(own, _lyricRoom);
        double room = own;
        if (own < _lyricRoom && _lyricRoomFor.Size == size && CompactLyrics && !_trackInPart && text.Length > 0 && text == _compactLyric
            && _mediaTrack is { State: MediaState.Playing } track && _lyrics.Following(track, DateTimeOffset.UtcNow, _lyricHold) is { } next && next.In <= BriefLine)
        {
            double coming = CompactTextWidth(next.Text, size);
            if (coming > own) room = Math.Min(_lyricRoom, coming);
        }
        _lyricRoomFor = (text, size); _lyricRoom = room;
        return room;
    }
    // The most content the middle text may widen the surface to: the widest the style may be on this monitor (the screen, or the
    // work area for the capsule, as when its width is set by hand), less the surface's insets.
    private double FollowContentLimit(CollapsedShape shape)
    {
        var style = shape.Style;
        var (monitor, work) = style == CompactStyle.Capsule ? (_screenMonitor, _screenWork) : (MonitorBoundsDip, WorkDip);
        double span = CollapsedGeometry.WidthRange(style, monitor, work, _scale).Max;
        double insets = CollapsedGeometry.SurfaceWidth(style, shape.Surface.Height, 1, _scale) - 1;
        return double.IsFinite(span) && span > 0 ? Math.Max(0, span - Math.Max(0, insets)) : double.PositiveInfinity;
    }
    // Collapsed middle caption: title · artist, or artist · title when chosen (DeckSettings.MusicCaptionOrder).
    private string TrackCaption(MediaTrack track) => track.CaptionFor(Settings.MusicCaptionOrder);
    private TextBlock LyricsStatusBlock(string text, double font, double line, bool center)
    {
        var block = UI.Fixed(text, font, line, Look.Tertiary);
        block.TextAlignment = center ? TextAlignment.Center : TextAlignment.Left;
        block.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetName(block, text);
        return block;
    }
    // The collapsed music part's words, by its middle text: the title, or the lyric; while a track change shows there
    // (_trackInPart), the title whatever the middle text.
    private string CompactMusicLine(MediaTrack track)
    {
        if (Settings.MusicText == CompactMusicText.None) return "";
        if (_trackInPart || Settings.MusicText == CompactMusicText.Title) return TrackCaption(track);
        _compactLyric = CurrentLyrics(track).Current;
        return CompactLyricText(track, _compactLyric);
    }
    // The collapsed lyric: the line, or the title / status without one, and for an instrumental when chosen (DeckSettings.MusicInstrumentalTitle).
    // A song no lyrics were found for shows its title, not "No lyrics": the row then still says what is playing. The
    // instrumental's choice comes first, as an instrumental's line is "♪" (Lyrics.At), never empty.
    private string CompactLyricText(MediaTrack track, string line)
    {
        if (Settings.MusicInstrumentalTitle && _lyrics.Instrumental) return TrackCaption(track);
        if (line.Length > 0) return line;
        if (_lyricsState != MusicLyricsState.None && LyricsStatusLabel is { Length: > 0 } status) return status;
        return TrackCaption(track);
    }
    // Right after a song change the player has not said yet where the new song is: it says so (TimelinePending), or its timeline
    // went away with the previous song and the page still keeps the bar's room for it (MusicTimelineHold), in any player and
    // with or without full control. Timed lyrics are then shown on the page from the song's start, laid out as timed lyrics,
    // rather than whole from the top until the timeline comes and then laid out again with the first line in the middle. A
    // timeline that has not come once the hold ends, or at most LyricsWait after the song changed, may never come (or the
    // player keeps saying it will): the lyrics are then shown whole, the first line at the top. The collapsed row keeps the
    // title meanwhile.
    private bool LyricsAwaitTimeline(MediaTrack track)
    {
        var now = DateTimeOffset.UtcNow;
        return !track.HasTimeline && (track.TimelinePending || _timelineHold.Holds(now)) && now - _songChangedAt < LyricsWait
            && _lyrics.Synced && _lyrics.Lines.Count > 0;
    }
    private LyricWindow CurrentLyricWindow(MediaTrack track, TimeSpan position, int before, int after)
    {
        if (!NeedsLyrics || track.State == MediaState.Stopped) return LyricWindow.Empty;
        if (track.IsQqMusic && _lyrics.Lines.Count == 0 && !_lyrics.Instrumental) return LyricWindow.Only(track.CurrentLyric ?? "");
        if (LyricsAwaitTimeline(track)) return _lyrics.Around(0, before, after);
        return _lyrics.Around(track, position, before, after, _lyricHold);
    }
    // The color taken from the playing song's cover; null without one, or when the cover gave no color.
    internal Color? CoverColor => _mediaCover is not null && _mediaTrack is { State: not MediaState.Stopped } ? _coverAccent : null;
    // The collapsed title: it scrolls its laps once per text (MemoryPlan.ScrollLaps).
    private MusicMarquee CompactTitle(string text, double width, CompactMusicLayout layout)
    {
        var title = new MusicMarquee { Text = text, Width = width, Height = layout.TextHeight, FontSize = layout.TextFont, EdgeWidth = layout.TextEdge,
            ScrollAllowed = layout.TextScrolls, Backdrop = MarqueeBackdrop(compact: true), InkFade = MarqueeInkFade(compact: true),
            // On the row's midline, as the figures of the parts beside it.
            Middle = CompactLine.Middle(layout.TextHeight, VisualTreeHelper.GetDpi(this).DpiScaleX),
            Laps = true, Rested = text.Length > 0 && text == _compactTitleRested };
        title.Finished += () => { if (ReferenceEquals(_compactMarquee, title)) _compactTitleRested = title.Text; };
        return title;
    }
    // The panel closed: the collapsed title scrolls its laps again, as the row comes back into view. (Reaching the island
    // opens the panel, so the collapsed title is not seen while the pointer is on it.)
    private void ReplayCompactTitle() { _compactTitleRested = null; _compactMarquee?.Replay(); }

    private void RenderCompactMusic()
    {
        // The collapsed shape gives the row's width in DIPs and the height scale; every size below follows from them.
        var shape = Collapsed; _compactRendered = shape;
        double scale = CompactMusicLayout.SafeScale(shape.Scale);
        double contentWidth = CompactContentWidth(shape);
        bool media = Settings.ShowsMusic(EffectiveStyle) && _mediaTrack is { State: not MediaState.Stopped };
        bool showCover = Settings.MusicCompactCover && !PausedHides(PausedMusicHide.Cover), hideText = PausedHides(PausedMusicHide.Text);
        bool equalizer = CompactEqualizerShown;
        string text = media && !hideText ? CompactMusicLine(_mediaTrack!) : "";
        var apps = Settings.ShowsSummary(EffectiveStyle) ? Settings.EnabledApps : [];
        var steadyItems = Settings.ShowsSummary(EffectiveStyle) ? QuotaRings(Settings.EnabledApps) : [];
        // The clock keeps its own width; shown alone, it is centred.
        var clock = Settings.ShowsClock(EffectiveStyle) ? new ClockFace(Settings.ClockStyle, Settings.Clock24Hour, Settings.ClockSeconds, ClockFace.Palette(Settings, CoverColor, Look), DateTime.Now, scale, Look, ClockDate.Of(Settings)) { Dpi = VisualTreeHelper.GetDpi(this).DpiScaleX } : null;
        // The file transfer's count keeps one width, as the clock does; with both, they are counted as one fixed part with a gap between.
        var transfer = TransferBadge(scale);
        double dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        // The devices' batteries keep one width too (as many devices as show, each with the room of its widest figure), counted with them.
        var devices = CompactDevices(scale);
        double devicesWidth = devices is null ? 0 : DevicePixels.Up(devices.PreferredWidth, dpi);
        var weather = CompactWeather(scale);
        double weatherWidth = weather?.Width ?? 0;
        // The notices (the unread notices and the coding agents' sessions), as the file transfer's count: a fixed part whose
        // width follows its icons and words (MainWindow.CompactAttention.cs).
        var notices = CompactAttention(scale, 0);
        double noticesWidth = notices?.Width ?? 0;
        // The planner's part (today's event, to-dos and note), a fixed part as well (MainWindow.CompactAgenda.cs).
        var agenda = CompactAgenda(scale);
        double agendaWidth = agenda?.Width ?? 0;
        double transferWidth = transfer?.Width ?? 0, fixedFace = FixedFace(scale, clock?.ReservedWidth ?? 0, transferWidth, devicesWidth, weatherWidth, noticesWidth, agendaWidth);
        // The system readings ask for the width of everything chosen, on whole device pixels; the whole ones that fit their region show.
        var strip = Settings.ShowsMonitor(EffectiveStyle) ? new MonitorStrip(Settings.CompactReadings, MonitorThemeColors.Strip(Settings, Look), scale,
            !(media && showCover) && !equalizer && apps.Count == 0 && text.Length == 0 && clock is null && transfer is null && devices is null && weather is null && notices is null && agenda is null, _stripPresence, dpi, _stripUnavailable = _stripAdmission.Hidden, _stripAdmission, coreDisplay: Settings.CoreDisplay, free: Settings.MonitorShowFree, matrixColumns: Settings.CoreMatrixColumns,
                coreCount: _app.Monitor?.Latest?.Cpu.OrDefault?.Cores.Count ?? 0) : null;
        _stripLayout = _stripAdmission.Layout;
        // Readings that do not fit scroll through a window of whole readings, as the rings do (CompactSpacing.Window).
        double ringDiameter = QuotaRing.Diameter(Settings.QuotaRingStyle);
        // A surface with a width of its own keeps it. Short of room, the notices' part and the devices' batteries keep their whole
        // content and glide through a narrower window (CompactScroll); the planner's part gives way after them.
        double noticesWhole = noticesWidth, devicesWhole = devicesWidth;
        // The fixed parts the surface must hold at the least (CompactMusicLayout.RequiredWidth), which is as narrow as it can be
        // dragged or set: with auto width, the parts as they show; with a width of its own, the notices' part, the devices'
        // batteries and the planner's part at their least, so the surface narrows to where they glide or give way.
        double leastFace = fixedFace;
        if (!Settings.CompactAutoWidth(EffectiveStyle) && (notices is not null || agenda is not null || devices is not null))
        {
            double given = GivenContentWidth();
            double noticesLeast = notices is null ? 0 : Math.Min(noticesWhole, CompactAttention(scale, AttentionLevels - 1)?.Width ?? noticesWhole);
            // The smallest form was built only to be measured: the row shows the whole part again.
            if (notices is not null) notices = CompactAttention(scale, 0);
            double devicesLeast = devices is null ? 0 : Math.Min(devicesWhole, DevicePixels.Up(devices.LeastWidth, dpi));
            double agendaLeast = agenda is null ? 0 : Math.Min(agendaWidth, CompactAgendaLeast(scale));
            leastFace = FixedFace(scale, clock?.ReservedWidth ?? 0, transferWidth, devicesLeast, weatherWidth, noticesLeast, agendaLeast);
            bool textShown = media && !hideText && Settings.MusicText != CompactMusicText.None;
            double ringNeed = apps.Count > 0 ? CompactMusicLayout.RingSizeFor(ringDiameter, scale) : 0, readingNeed = CompactSpacing.Minimum(strip?.ItemWidths() ?? [], strip?.Gap ?? 0);
            // The rings and the readings at their whole widths: every ring (as CompactMusicLayout.Calculate spaces them) and every
            // reading the strip asks for.
            double ringsWhole = apps.Count == 0 ? 0 : apps.Count * ringNeed + (apps.Count - 1) * CompactMusicLayout.Whole(8 * CompactMusicLayout.SafeScale(scale));
            double readingsWhole = strip is null ? 0 : Math.Max(readingNeed, strip.PreferredWidth);
            double lack = CompactMusicLayout.RequiredWidth(scale, media, textShown, fixedFace, ringsWhole, readingsWhole, equalizer, Settings.EqualizerBars, showCover) - given;
            // Short of room, the parts that can narrow all narrow together, each giving up a share in proportion to its whole width
            // (ShrinkShares) down to its least: the rings and the readings (one carousel's room: they turn through what is left for
            // them, CompactSpacing.Share), the notices' part (gliding, down to its smallest form: one icon for each group and the
            // number), the devices' batteries (gliding, down to one device) and the planner's part (CompactAgendaFitted, down to
            // its marks).
            if (lack > .5)
            {
                var gives = ShrinkShares(lack, [(ringsWhole + readingsWhole, ringNeed + readingNeed), (noticesWhole, noticesLeast), (devicesWhole, devicesLeast), (agendaWidth, agendaLeast)]);
                // On whole device pixels, rounded down so the row never needs more than the surface has.
                double Window(double whole, double give, double least) => give <= 0 ? whole : Math.Max(least, DevicePixels.Down(whole - give, dpi));
                noticesWidth = Window(noticesWhole, gives[1], noticesLeast);
                devicesWidth = Window(devicesWhole, gives[2], devicesLeast);
                if (agenda is not null && gives[3] > 0)
                {
                    agenda = CompactAgendaFitted(scale, agenda, agendaWidth - gives[3]);
                    agendaWidth = agenda?.Width ?? 0;
                }
                fixedFace = FixedFace(scale, clock?.ReservedWidth ?? 0, transferWidth, devicesWidth, weatherWidth, noticesWidth, agendaWidth);
            }
        }
        var layout = CompactMusicLayout.Calculate(contentWidth, scale, media, apps.Count, text.Length > 0, fixedFace, strip?.PreferredWidth ?? 0, equalizer, Settings.EqualizerBars, showCover, ringDiameter);
        double detailGap = Settings.ShowsQuotaDetails ? Math.Round(12 * layout.Scale) : layout.RingGap;
        var quotaStrip = Settings.ShowsQuotaDetails && apps.Count > 0
            ? new QuotaStrip(QuotaDetailItems(apps), layout, detailGap, dpi, Look) : null;
        var steadyQuotaStrip = quotaStrip;
        // An auto-width surface takes the width of what the row shows; the new shape builds the row again. The lyric's changing
        // length is left out, so the width changes only when the content itself does, unless the middle text follows its length
        // (below).
        int steadyRings = apps.Count;
        bool steadyText = media && !hideText && Settings.MusicText != CompactMusicText.None;
        double wanted = CompactMusicLayout.NaturalWidth(scale, media, steadyRings, steadyText, fixedFace, strip?.PreferredWidth ?? 0, dpi, equalizer, Settings.EqualizerBars, showCover, ringDiameter, ringsWidth: steadyQuotaStrip?.PreferredWidth ?? 0);
        // Middle text that follows its length (TextFollowsLength) asks for the room of what it shows instead of the fixed slot:
        // the lyric line, or the title where the lyric shows it (no line yet, an instrumental with MusicInstrumentalTitle). Text
        // hidden while paused asks for no room at all.
        double textSlot = 0;
        double steadyWanted = wanted;
        _compactFollowSpec = default;
        if (steadyText && TextFollowsLength)
        {
            double textWidth = LyricRoomWidth(text, layout.TextFont);
            textSlot = steadyQuotaStrip is not null && textWidth > 0
                ? CompactMusicLayout.MeasuredTextSlot(textWidth)
                : CompactMusicLayout.FollowSlot(textWidth, scale);
            double natural = CompactMusicLayout.NaturalWidth(scale, media, steadyRings, steadyText, fixedFace, strip?.PreferredWidth ?? 0, dpi, equalizer, Settings.EqualizerBars, showCover, ringDiameter, textSlot, steadyQuotaStrip?.PreferredWidth ?? 0);
            wanted = CompactMusicLayout.FollowWidth(natural, steadyWanted, FollowContentLimit(shape));
            _compactFollowSpec = (true, scale, media, steadyRings, fixedFace, strip?.PreferredWidth ?? 0, dpi, equalizer, Settings.EqualizerBars, showCover, ringDiameter, steadyQuotaStrip?.PreferredWidth ?? 0, steadyWanted, steadyQuotaStrip is not null);
        }
        _compactTextSlot = textSlot;
        // The surface is never narrower than what the row must show (CompactMusicLayout.RequiredWidth).
        var readingWidths = strip?.ItemWidths() ?? [];
        double requiredRing = steadyQuotaStrip is not null ? layout.RingSize
            : steadyRings > 0 ? CompactMusicLayout.RingSizeFor(ringDiameter, scale) : 0;
        double required = CompactMusicLayout.RequiredWidth(scale, media, steadyText, leastFace,
            requiredRing, CompactSpacing.Minimum(readingWidths, strip?.Gap ?? 0), equalizer, Settings.EqualizerBars, showCover);
        if (double.IsNaN(_compactWanted) || Math.Abs(wanted - _compactWanted) > .5 || Math.Abs(required - _compactRequired) > .5)
        { _compactWanted = wanted; _compactRequired = required; Dispatcher.BeginInvoke(DispatcherPriority.Background, FitCompactToContent); }
        double row = layout.RowHeight, unit = CompactMusicLayout.Gap(scale);
        var grid = new Grid { Width = SnapDown(contentWidth, dpi), Height = row };
        // Each part shows whole or not at all. The title wants the share the layout gives it, which follows the row's width and
        // never the text: the row is not built again for a new lyric line, so a width taken from one line would stay with the
        // lines after it, and the parts would move whenever it was. The rings and the readings share what the other parts and
        // the gaps between all of them leave (CompactSpacing.Share): each shows at least its narrowest window and scrolls through
        // the rest, and they widen by turns. Room neither can use goes back to the title, then to the gaps between the parts,
        // before the row is centred (CompactSpacing.Arrange).
        bool hasCover = media && showCover && layout.CoverWidth >= layout.CoverSize - .001, hasEqualizer = equalizer && layout.EqualizerWidth >= layout.EqualizerSize - .001;
        bool hasFixed = fixedFace > 0 && layout.ClockWidth >= fixedFace - .001;
        bool hasClock = clock is not null && hasFixed, hasTransfer = transfer is not null && hasFixed, hasDevices = devices is not null && hasFixed, hasNotices = notices is not null && hasFixed, hasAgenda = agenda is not null && hasFixed, hasText = layout.TextWidth > 0 && text.Length > 0;
        double titleWanted = hasText ? layout.TextWidth : 0;
        if (hasText && quotaStrip is not null && textSlot > 0) titleWanted = textSlot;
        double shortest = CompactMusicLayout.Whole(CompactMusicLayout.MinimumText * scale);
        // The title's first room: the room its text asked for when it follows its length, else TitleMax.
        double titleFirst = textSlot > 0 ? textSlot : CompactMusicLayout.Whole(CompactSpacing.TitleMax * scale);
        double titleShare = hasText ? Math.Min(titleWanted, Math.Max(shortest, titleFirst)) : 0;
        double titleFloor = hasText ? Math.Min(shortest, titleWanted) : 0;
        IReadOnlyList<double> ringWidths = quotaStrip is not null ? quotaStrip.ItemWidths : apps.Select(_ => layout.RingSize).ToList();
        bool hasRings = ringWidths.Count > 0, hasReadings = readingWidths.Count > 0;
        bool hasWeather = hasFixed && weather is not null;
        int parts = (hasWeather ? 1 : 0) + (hasCover ? 1 : 0) + (hasEqualizer ? 1 : 0) + (hasClock ? 1 : 0) + (hasTransfer ? 1 : 0) + (hasDevices ? 1 : 0) + (hasNotices ? 1 : 0) + (hasAgenda ? 1 : 0) + (hasText ? 1 : 0) + (hasRings ? 1 : 0) + (hasReadings ? 1 : 0);
        double others = (hasWeather ? weatherWidth : 0) + (hasCover ? layout.CoverSize : 0) + (hasEqualizer ? layout.EqualizerSize : 0) + (hasClock ? clock!.ReservedWidth : 0) + (hasTransfer ? transferWidth : 0) + (hasDevices ? devicesWidth : 0) + (hasNotices ? noticesWidth : 0) + (hasAgenda ? agendaWidth : 0) + Math.Max(0, parts - 1) * unit;
        double pool = SnapDown(contentWidth, dpi) - others - titleShare;
        // Too short for both narrowest windows, the title gives way down to its shortest.
        double ringGap = quotaStrip is not null ? detailGap : layout.RingGap;
        double needed = CompactSpacing.Minimum(ringWidths, ringGap) + CompactSpacing.Minimum(readingWidths, strip?.Gap ?? 0);
        if (pool < needed) pool += Math.Min(needed - pool, Math.Max(0, titleShare - titleFloor));
        double readingMinimum = CompactSpacing.Minimum(readingWidths, strip?.Gap ?? 0);
        IReadOnlyList<double> ringSlots = quotaStrip is null ? ringWidths
            : CompactSpacing.DetailSlots(ringWidths, ringGap, layout.RingSize, pool, readingMinimum);
        var (rings, readings) = CompactSpacing.Share(ringSlots, ringGap, readingWidths, strip?.Gap ?? 0, pool);
        if (quotaStrip is not null && ringSlots != ringWidths && rings.Window > 0)
            rings.Travel = Math.Max(0, quotaStrip.PreferredWidth - rings.Window);
        // While the surface is dragged the windows take the room as it comes, an item cut at the edge, and ease back to whole items
        // when it settles (MainWindow.CompactFlow.cs): the row follows the pointer as 1.2.1's did, with no jump per item.
        double flow = CompactFlow();
        double ringCut = 0, readingCut = 0;
        if (flow <= 0) { _restRings = rings.Window; _restReadings = readings.Window; _restHeld = true; }
        else
        {
            var live = CompactSpacing.ShareFlowing(ringSlots, ringGap, readingWidths, strip?.Gap ?? 0, pool);
            // While the flow rises the windows start from those of the rest; while it falls, from the whole items of the width it stopped at.
            bool rising = FlowRising;
            if (!rising) _restHeld = false;
            else if (!_restHeld) { _restRings = rings.Window; _restReadings = readings.Window; _restHeld = true; }
            (int Count, double Window, int Gaps, double Travel) Blend((int Count, double Window, int Gaps, double Travel) whole, (int Count, double Window, int Gaps, double Travel) now, double rest)
                => (now.Count, RowFlow.Window(rising && rest >= 0 ? rest : whole.Window, now.Window, flow), 0, 0);
            rings = Blend(rings, live.First, _restRings); readings = Blend(readings, live.Second, _restReadings);
            ringCut = CompactSpacing.CutFade(ringWidths, ringGap, rings.Window, Math.Min(layout.RingEdge, unit));
            readingCut = CompactSpacing.CutFade(readingWidths, strip?.Gap ?? 0, readings.Window, Math.Min(Snap(layout.TextEdge, dpi), unit));
        }
        var shown = new List<(object Part, CompactSpacing.Part Size)>();
        if (hasCover) shown.Add(("cover", new(layout.CoverSize)));
        foreach (var part in Settings.CompactOrder(EffectiveStyle))
        {
            if (part == CompactPart.Weather && hasWeather) shown.Add((part, new(weatherWidth)));
            if (part == CompactPart.Rings && rings.Window > 0) shown.Add((part, new(rings.Window)));
            else if (part == CompactPart.Music && hasText) shown.Add((part, new(0)));
            else if (part == CompactPart.Monitor && readings.Window > 0) shown.Add((part, new(readings.Window)));
            else if (part == CompactPart.Equalizer && hasEqualizer) shown.Add((part, new(layout.EqualizerSize)));
            else if (part == CompactPart.Clock && hasClock) shown.Add((part, new(clock!.ReservedWidth)));
            else if (part == CompactPart.Transfer && hasTransfer) shown.Add((part, new(transferWidth)));
            else if (part == CompactPart.Devices && hasDevices) shown.Add((part, new(devicesWidth)));
            else if (part == CompactPart.Notices && hasNotices) shown.Add((part, new(noticesWidth)));
            else if (part == CompactPart.Agenda && hasAgenda) shown.Add((part, new(agendaWidth)));
        }
        int title = shown.FindIndex(entry => entry.Part is CompactPart.Music);
        // One gap between every two parts; what is left widens them evenly and then centres the row.
        var place = CompactSpacing.Arrange([.. shown.Select(entry => entry.Size)], title, titleWanted, shortest, grid.Width, unit, scale, dpi, titleFirst);
        bool animate = Animates;
        for (int i = 0; i < shown.Count; i++)
        {
            double left = place.Left[i], room = place.Room[i];
            FrameworkElement element;
            switch (shown[i].Part)
            {
                case CompactPart.Weather:
                    element = CompactRegion(weather!, room, weatherWidth, weather!.Height, row, RegionAnchor.Left, dpi); break;
                case "cover":
                    var cover = MusicVisuals.Cover(_mediaCover, layout.CoverSize, layout.CoverRadius, look: Look); AutomationProperties.SetName(cover, TrackCaption(_mediaTrack!));
                    element = CompactRegion(cover, room, layout.CoverSize, layout.CoverSize, row, RegionAnchor.Left, dpi); break;
                case CompactPart.Equalizer:
                    _compactEqualizer = new MusicEqualizer { Bars = Settings.EqualizerBars, Width = layout.EqualizerSize, Height = layout.EqualizerHeight, BarWidth = layout.EqualizerBar, Color = EqualizerColor, OnRowLine = true };
                    element = CompactRegion(_compactEqualizer, room, layout.EqualizerSize, layout.EqualizerHeight, row, RegionAnchor.Left, dpi); break;
                case CompactPart.Clock:
                    element = CompactRegion(clock!, room, clock!.ReservedWidth, clock.Height, row, RegionAnchor.Left, dpi); _compactClock = clock; break;
                case CompactPart.Transfer:
                    element = CompactRegion(transfer!, room, transferWidth, transfer!.Height, row, RegionAnchor.Left, dpi); break;
                case CompactPart.Devices:
                    if (devicesWidth < devicesWhole - .5)
                    {
                        string key = "devices|" + devices!.PreferredWidth.ToString("F1", System.Globalization.CultureInfo.InvariantCulture);
                        element = CompactRegion(Scrolled(devices, devicesWhole, devices.Height, devicesWidth, scale, key), room, devicesWidth, devices.Height, row, RegionAnchor.Left, dpi);
                        break;
                    }
                    devices!.Width = devicesWidth;
                    element = CompactRegion(devices, room, devicesWidth, devices.Height, row, RegionAnchor.Left, dpi); break;
                case CompactPart.Notices:
                    if (noticesWidth < noticesWhole - .5)
                    {
                        var scroll = Scrolled(notices!, noticesWhole, notices!.Height, noticesWidth, scale, "notices|" + _noticeStripShown + "|" + _agentStripShown);
                        // The pointer on the window, not on the part gliding through it, opens the notices page (PointerOnNotices).
                        if (_compactNotices is not null) _compactNotices = scroll;
                        element = CompactRegion(scroll, room, noticesWidth, notices.Height, row, RegionAnchor.Left, dpi);
                        break;
                    }
                    element = CompactRegion(notices!, room, noticesWidth, notices!.Height, row, RegionAnchor.Left, dpi); break;
                case CompactPart.Agenda:
                    element = CompactRegion(agenda!, room, agendaWidth, agenda!.Height, row, RegionAnchor.Left, dpi); break;
                case CompactPart.Rings when quotaStrip is not null:
                    if (rings.Travel > 0 || ringCut > 0 || flow > 0 && quotaStrip.PreferredWidth > rings.Window + .5)
                    {
                        if (quotaStrip.Items.Count == 1)
                        {
                            element = QuotaStrip.CreatePinnedRow(quotaStrip.Items[0], layout, dpi, rings.Window, Math.Min(layout.RingEdge, place.Gap), _quotaElapsed, animate, ringCut, Look, out var pinned);
                            _quotaCarousel = pinned;
                        }
                        else
                        {
                            var carousel = new ReadingsCarousel(quotaStrip, rings.Window, rings.Travel, Math.Min(layout.RingEdge, place.Gap), _quotaElapsed, animate, ringCut);
                            _quotaCarousel = carousel;
                            element = carousel;
                        }
                    }
                    else
                        element = CompactRegion(quotaStrip, room, quotaStrip.PreferredWidth, quotaStrip.RowHeight, row, RegionAnchor.Left, dpi);
                    break;
                case CompactPart.Rings:
                    element = _quotaCarousel = new QuotaCarousel(steadyItems, layout.RingSize, layout.RingThickness, layout.RingScale, layout.RingGap, rings.Count, Math.Min(layout.RingEdge, place.Gap), _quotaElapsed, animate,
                        flow > 0 ? rings.Window : null, ringCut, rowHeight: row); break;
                case CompactPart.Music:
                    element = _compactMarquee = CompactTitle(text, room, layout); break;
                default:
                    // The readings that fit stand still; more scroll through the window. Either way they need sampling.
                    strip!.Margin = new Thickness(0); _compactStrip = strip;
                    // The fades lie over the gaps beside the window, no wider than those.
                    // A window narrower than the readings clips them from their start; the strip alone, narrower than what it draws, would
                    // show the middle of them (centred).
                    if (readings.Travel > 0 || readingCut > 0 || flow > 0 && strip.PreferredWidth > readings.Window + .5) element = _stripCarousel = new ReadingsCarousel(strip, readings.Window, readings.Travel, Math.Min(Snap(layout.TextEdge, dpi), place.Gap), _stripElapsed, animate, readingCut);
                    else { strip.Width = room; element = strip; }
                    break;
            }
            // What the part opens the panel on when the pointer is at it (HoverPartAt, MainWindow.Hover.cs).
            element.Tag = HoverPartOf(shown[i].Part);
            element.SetValue(CompactPartOfProperty, shown[i].Part);
            // The carousels' fades lie outside their window (a negative margin); the margin puts the window at its place. Down the
            // row every part's midline is put on the row's, a whole device pixel below its top (CompactLine): the parts place their
            // marks and their text against that one line, whatever their own heights.
            bool sized = double.IsFinite(element.Height);
            element.Margin = new Thickness(element.Margin.Left + left, sized ? CompactLine.Top(row, element.Height, dpi) : 0, element.Margin.Right, 0);
            element.HorizontalAlignment = HorizontalAlignment.Left; element.VerticalAlignment = sized ? VerticalAlignment.Top : VerticalAlignment.Center;
            grid.Children.Add(element);
        }
        CompactRings.Children.Add(grid); UpdateMusicTimer();
        // The readings were built with the row; they start or stop the sampler and take the newest reading.
        _stripShowing = false; UpdateMonitorDemand();
    }
    // The surface moves to a new width for its middle text's length (SetExpanded, a content resize). The row is built at once for the
    // new width and centred in the surface, so the cover and the parts at the ends stood at their new places from the first frame and
    // the moving edges only uncovered or covered them. Instead each part starts where it was and travels with its end of the surface:
    // the parts before the text with the left end, the parts after it with the right end, on the surface's own curve. The text
    // itself does not travel: the two ends move by the same amount, so the middle of its room stays where it is, and the text,
    // centred in its room, is in the middle of the room all through the move. (It used to travel with the left end: a shorter
    // line stood at the left of the old room, the gap all on its right, and the surface seemed to draw in from the right alone.)
    // A longer line shows as much as the room holds, from its middle outwards, so it never runs under the parts beside it.
    // delta: the surface's change of width.
    private void SlideCompactRow(double delta, int duration, Track track, IEasingFunction easing)
    {
        if (duration <= 0 || !double.IsFinite(delta) || Math.Abs(delta) < .5 || _compactMarquee is not { } title
            || CompactRings.Children.Count == 0 || CompactRings.Children[0] is not Grid grid) return;
        int at = grid.Children.IndexOf(title);
        if (at < 0) return;
        double half = delta / 2;
        for (int i = 0; i < grid.Children.Count; i++)
        {
            if (i == at) continue;
            var part = grid.Children[i];
            var shift = new TranslateTransform(i < at ? half : -half, 0);
            var own = part.RenderTransform;
            part.RenderTransform = own is null || own.Value.IsIdentity ? shift : new TransformGroup { Children = { own, shift } };
            var slideAnim = Timed(new DoubleAnimation { To = 0, EasingFunction = easing }, duration, track);
            Timeline.SetDesiredFrameRate(slideAnim, 30);
            shift.BeginAnimation(TranslateTransform.XProperty, slideAnim);
        }
        if (delta <= 0 || !double.IsFinite(title.Width) || !double.IsFinite(title.Height)) return;
        double held = Math.Max(0, title.Width - delta);
        var room = new RectangleGeometry(new Rect((title.Width - held) / 2, 0, held, title.Height));
        title.Clip = room;
        var open = Timed(new RectAnimation { To = new Rect(0, 0, title.Width, title.Height), EasingFunction = easing }, duration, track);
        Timeline.SetDesiredFrameRate(open, 30);
        open.Completed += (_, _) => { if (ReferenceEquals(title.Clip, room)) title.Clip = null; };
        room.BeginAnimation(RectangleGeometry.RectProperty, open);
    }
    // One ring per application (QuotaRing.For), in the chosen style with the application's chosen quotas, every quota in the
    // tooltip, and the application's letter inside when the setting asks for it, so the rings are told apart by more than their color.
    private (IReadOnlyList<double?> Shares, string Color, string Tip, string Letter, bool Stale)[] QuotaRings(IReadOnlyList<AppEntry> apps) => apps.Select(entry =>
    {
        var snapshot = DashboardUsage.Quota(entry, Snapshots);
        var ring = QuotaRing.For(snapshot, entry, Settings.QuotaRingStyle, Settings.QuotaRingRemaining);
        // The display name (AppEntry.Name: the name the user gave the application, else the source's own), so a renamed application's letter follows.
        // A reading of the previous run (UsageLastSeen) shows dimmed, and its tip says when it was read.
        bool stale = snapshot.LastSeenAt is not null;
        return (ring.Shares, Look.QuotaTheme(entry), entry.Name + " · " + ring.Detail + (snapshot.LastSeenAt is { } seen ? " · " + UsageLastSeen.Label(seen, DateTimeOffset.Now) : ""), CompactMusicLayout.RingLetterFor(Settings.QuotaRingLetters, entry.Name), stale);
    }).ToArray();

    private string _compactResetState = "";
    private string CompactResetSignature(IReadOnlyList<AppEntry> apps, DateTimeOffset now)
        => string.Join('\n', apps.SelectMany(entry => QuotaRing.DetailMetrics(DashboardUsage.Quota(entry, Snapshots), entry, Settings.QuotaRingStyle))
            .Select(metric => QuotaRing.CompactReset(metric.ResetAt, now)));

    private bool CompactResetsChanged()
    {
        if (!Settings.ShowsSummary(EffectiveStyle) || !Settings.ShowsQuotaDetails || !Settings.QuotaRingResets || EffectiveStyle == CompactStyle.Line)
            return false;
        string state = CompactResetSignature(Settings.EnabledApps, DateTimeOffset.Now);
        if (state == _compactResetState) return false;
        _compactResetState = state;
        return true;
    }

    private IReadOnlyList<QuotaStripItem> QuotaDetailItems(IReadOnlyList<AppEntry> apps)
    {
        var now = DateTimeOffset.Now;
        bool showLabel = Settings.QuotaRingLabels, showFigure = Settings.WritesQuotaFigure, showReset = Settings.QuotaRingResets, ringless = !Settings.ShowsQuotaRings;
        if (showReset) _compactResetState = CompactResetSignature(apps, now);
        return apps.Select(entry =>
        {
            var snapshot = DashboardUsage.Quota(entry, Snapshots);
            var ring = QuotaRing.For(snapshot, entry, Settings.QuotaRingStyle, Settings.QuotaRingRemaining);
            bool stale = snapshot.LastSeenAt is not null;
            string tip = entry.Name + " · " + ring.Detail + (snapshot.LastSeenAt is { } seen ? " · " + UsageLastSeen.Label(seen, now) : "");
            string name = Settings.WritesQuotaName ? entry.Name : "";
            string? lastGroup = null;
            var details = new List<QuotaDetailEntry>();
            foreach (var metric in QuotaRing.DetailMetrics(snapshot, entry, Settings.QuotaRingStyle))
            {
                string group = QuotaRing.GroupName(metric.Label);
                bool sameGroup = group.Length > 0 && string.Equals(group, lastGroup, StringComparison.Ordinal);
                lastGroup = group;
                var detail = new QuotaDetailEntry(
                    showLabel ? QuotaRing.CompactMetricLabel(metric, omitGroup: sameGroup) : "",
                    showFigure ? QuotaRing.MetricFigure(metric, entry, Settings.QuotaRingRemaining) : "",
                    showReset ? QuotaRing.CompactReset(metric.ResetAt, now) : "");
                if (detail.Any) details.Add(detail);
            }
            // Without a ring, an application with nothing of what is chosen to write (no reset time, say) is written by its name,
            // so it does not drop out of the row.
            if (ringless && name.Length == 0 && details.Count == 0) name = entry.Name;
            return new QuotaStripItem(ring.Shares, Look.QuotaTheme(entry), tip, CompactMusicLayout.RingLetterFor(Settings.QuotaRingLetters, entry.Name), stale, name, details, ringless);
        }).ToArray();
    }
    // The collapsed equalizer and the music page's share one color.
    private Brush EqualizerColor => MusicColor(Settings.EqualizerColor, Settings.EqualizerCustomColor, "equalizer");
    private Brush LyricInk => MusicColor(Settings.MusicLyricColor, Settings.MusicLyricCustomColor, "textPrimary", text: true);
    // A color chosen among the clock's swatches, drawn as the theme can show it on its surface; text needs more contrast than
    // bars. White, and every choice under high contrast, is the theme's own color (theme).
    private Brush MusicColor(ClockColor chosen, string custom, string theme, bool text = false)
    {
        Brush Readable(Color color)
        {
            var brush = new SolidColorBrush(Look.Readable(color, text ? PanelThemes.LevelContrast : PanelThemes.GraphicContrast)); brush.Freeze();
            return brush;
        }
        return ClockColors.Shown(chosen, Look.HighContrast) switch
        {
            ClockColor.Cover => text ? Readable(((SolidColorBrush)_musicAccent).Color) : _musicAccent,
            ClockColor.Custom => Readable(ClockFace.Parse(custom)),
            var preset when ClockColors.Swatches.Contains(preset) => Readable(ClockFace.Preset(preset, Look)),
            _ => UI.Brush(Look.Hex(theme))
        };
    }
    // The collapsed bars: while a song is playing, or at all times when chosen (EqualizerAlways — then system sound while idle).
    private bool CompactEqualizerShown => Settings.ShowsEqualizer(EffectiveStyle) && (Settings.EqualizerAlways || MusicAudioActive);
    // While bars move, the music ticks on the row clock (RowFrames), in the frames the scrolling text and the agents' spinners
    // take: the bars' own 33 ms timer added compositions of the layered window between theirs. They move as often as the memory
    // mode sets, collapsed (MemoryPlan.RowBarsFrames: 15, 15, 30) and on the open page (PageBarsFrames: 15, 30, 60).
    private bool _musicFrames;
    // Whether the bars' frames run at the open page's rate rather than the collapsed row's.
    private bool _musicFramesPage;
    private static readonly Func<MemoryPlan, int> PageBarsRate = static plan => plan.PageBarsFrames, RowBarsRate = static plan => plan.RowBarsFrames;
    private bool MusicFrame(double now)
    {
        if (_musicFrames) TickMusic();
        return _musicFrames;
    }
    private void StopMusicTicks()
    {
        _musicTick.Stop();
        if (_musicFrames) { _musicFrames = false; RowFrames.Stop(_musicTick); }
    }
    private void UpdateMusicTimer()
    {
        SyncAudioEventSubscription();
        bool musicVisible = MusicPresentationVisible, systemVisible = SystemLevelsVisible;
        _app.PresentMedia(this, PlayerLevelsVisible, systemVisible);
        _app.PresentMusicPage(this, MusicPageShown);
        bool progressVisible = !_expanded && EffectiveStyle == CompactStyle.Line && Settings.MusicIndicatorProgress && _mediaTrack is { HasTimeline: true, State: not MediaState.Stopped };
        bool animations = Animates;
        // A paused song rests at the start of its line; an endless scroll would keep the window composing for hours. So does a
        // display that is off: the line rests until it is back. A title that does not fit scrolls in high contrast too (TextScrolls).
        _compactMarquee?.SetScrolling(TextScrolls && MusicAudioActive && SurfaceOnScreen && !_expanded && EffectiveStyle != CompactStyle.Line);
        UpdateLyricScrolling();
        UpdateQuotaCarousel();
        // When always-on system bars are silent and settled at rest, pause their frames; AudioLevelMeter.SoundResumed wakes them.
        bool systemActive = systemVisible && (_media?.AudioIdle != true || _compactEqualizer?.IsAtRest != true);
        bool needed = SurfaceOnScreen && (MusicAudioActive && (musicVisible || progressVisible) || animations && systemActive);
        // Frame-rate ticks only drive visible equalizer bars; the line indicator's progress moves a pixel every few seconds.
        bool bars = animations && (MusicAudioActive && PlayerLevelsVisible || systemActive);
        if (needed && bars)
        {
            _musicTick.Stop();
            bool page = _expanded;
            if (!_musicFrames || _musicFramesPage != page) { _musicFrames = true; _musicFramesPage = page; _lastMusicTick = DateTimeOffset.UtcNow; RowFrames.Start(_musicTick, MusicFrame, page ? PageBarsRate : RowBarsRate); }
        }
        else if (needed)
        {
            if (_musicFrames) { _musicFrames = false; RowFrames.Stop(_musicTick); }
            if (!_musicTick.IsEnabled) { _lastMusicTick = DateTimeOffset.UtcNow; _musicTick.Start(); }
        }
        else StopMusicTicks();
        if (_expanded || EffectiveStyle != CompactStyle.Line || !Settings.MusicIndicatorProgress || _mediaTrack is not { HasTimeline: true, State: not MediaState.Stopped }) MusicIndicator.Visibility = Visibility.Collapsed;
    }
    // The open page's title scrolls when it does not fit; the current lyric wraps instead of marqueuing.
    private void UpdateLyricScrolling()
    {
        bool open = TextScrolls
            && IsVisible && !IsSuppressed && !DisplayPower.Unseen && _expanded && IsMusicPage;
        _lyricCurrent?.SetScrolling(false); _musicTitle?.SetScrolling(open);
    }
    // The carousel runs its own timer and WPF animation; it only needs to know when it may move.
    private void UpdateQuotaCarousel()
    {
        bool running = !_expanded && SurfaceOnScreen;
        _quotaCarousel?.SetRunning(running, _pointerInside);
        _stripCarousel?.SetRunning(running, _pointerInside);
        _columnCarousel?.SetRunning(running, _pointerInside);
        foreach (var reading in _columnReadings) reading.SetRunning(running, _pointerInside);
        foreach (var carousel in _columnQuotaCarousels.Values) carousel.SetRunning(running, _pointerInside);
    }
    // With the display off or the session locked, nothing of the music is seen: the bars stop and the audio levels are not read.
    private bool MusicPresentationVisible => SurfaceOnScreen && _mediaTrack is { State: not MediaState.Stopped }
        && (_expanded ? IsMusicPage : (Settings.ShowsMusic(EffectiveStyle) || _compactEqualizer is not null));
    // The bars seen with a song: the music page's, or the collapsed row's.
    private bool PlayerLevelsVisible => MusicPresentationVisible && (_expanded || _compactEqualizer is not null);
    // The open music page, where a player's heart and playback mode show.
    private bool MusicPageShown => _expanded && IsMusicPage && SurfaceOnScreen;
    // The collapsed bars shown at all times read the whole system's sound while no song plays.
    private bool SystemLevelsVisible => !_expanded && SurfaceOnScreen
        && Settings.EqualizerAlways && _compactEqualizer is not null && !MusicAudioActive;
    // The display went off or came back on, or the session locked or unlocked (DisplayPower.Unseen): what runs only to be seen
    // stops or starts again.
    private void UpdateVisibleClocks() { ApplySecondClock(); ResumeAgentClock(); }
    private void DisplayPowerChanged() { UpdateMusicTimer(); UpdateMonitorDemand(); UpdateVisibleClocks(); }
    private bool MusicAudioActive => _mediaTrack is { State: MediaState.Playing };
    private void TickMusic()
    {
        var now = DateTimeOffset.UtcNow; double seconds = Math.Min(.5, (now - _lastMusicTick).TotalSeconds); _lastMusicTick = now;
        bool animations = Animates;
        bool playerVisible = PlayerLevelsVisible, systemVisible = SystemLevelsVisible;
        bool playing = animations && MusicAudioActive, compactPlaying = playing || animations && systemVisible;
        bool levels = playerVisible || systemVisible;
        float peak = levels ? _media?.Peak() ?? 0 : 0;
        // Captured audio drives the bars, as many values as the equalizer on show has bars (at whatever length it is set to), flowing
        // along them or one frequency band for each bar, as the equalizer setting chooses; the session peak is the fallback.
        var shown = _expanded ? IsMusicPage ? _musicEqualizer : null : _compactEqualizer;
        var bandLevels = shown is null ? default : _flowLevels.AsSpan(0, Math.Clamp(shown.Bars, 1, _flowLevels.Length));
        bool flowing = levels && shown is not null && _media?.FlowLevels(bandLevels, Settings.EqualizerMode) == true;
#if MEM_BENCH
        if ((MemBench.Hold & 1) == 0)
#endif
        if (_expanded && IsMusicPage) { if (_musicFrames && playing) _pageFrameTick = Environment.TickCount64; if (flowing) _musicEqualizer?.Show(bandLevels, playing); else _musicEqualizer?.Tick(peak, playing, seconds); }
        if (!_expanded) { if (flowing) _compactEqualizer?.Show(bandLevels, compactPlaying); else _compactEqualizer?.Tick(peak, compactPlaying, seconds); }
        if (systemVisible && !MusicAudioActive && _media?.AudioIdle == true && _compactEqualizer is { IsAtRest: true }) { StopMusicTicks(); return; }
#if MEM_BENCH
        if (_expanded && (MemBench.Hold & 4) != 0) return;
#endif
        if ((now - _positionTick).TotalMilliseconds >= 250) { _positionTick = now; UpdateMusicPosition(); }
    }
    private void DisposeMusic()
    {
        CloseSourceMenu(); StopMusicTicks(); RowFrames.Stop(this); _albumWaitTimer?.Stop(); _lyricsWaitTimer?.Stop(); _timelineHoldEnd?.Stop();
        _lyricsRequest?.Cancel(); _app.MediaChanged -= MediaChanged;
        if (_audioEventMedia is not null) { _audioEventMedia.AudioResumed -= OnAudioResumed; _audioEventMedia = null; }
        _app.Lyrics.AppleLyricsWritten -= LocalLyricsWritten; _app.Lyrics.KugouLyricsWritten -= LocalLyricsWritten;
        DisplayPower.Changed -= DisplayPowerChanged; ReleaseVolume(); _app.PresentMedia(this, false, false); _app.PresentMusicPage(this, false);
    }
}
