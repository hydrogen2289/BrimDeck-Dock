using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using BrimDeck.Core;
using BrimDeck.Core.Agenda;
using BrimDeck.Core.Agents;
using BrimDeck.Core.Notices;
using BrimDeck.Native;
using static BrimDeck.Tracks;
using Track = BrimDeck.Core.Notices.NoticeMotion.Track;

namespace BrimDeck;

// The panel's part of dynamic notices: its lane in the attention coordinator (notices and track changes take turns on its
// island), the notice shown on its island (IslandNotice), and the notices page.
public partial class MainWindow
{
    internal static readonly ControlTemplate NoticeButtonTemplate = BuildNoticeButtonTemplate();
    private static readonly FontFamily NoticeIconFont = new("Segoe Fluent Icons, Segoe MDL2 Assets");
    private IslandNotice? _noticeWindow;
    private System.Windows.Threading.DispatcherTimer? _prepareNoticeTimer;

    private static ControlTemplate BuildNoticeButtonTemplate()
    {
        var template = new ControlTemplate(typeof(Button)) { VisualTree = new FrameworkElementFactory(typeof(ContentPresenter)) };
        template.Seal();
        return template;
    }
    private bool _noticesSubscribed, _noticesRenderQueued, _keepPageOnOpen;
    // Notices unread when the page came into view, and those that arrived unread while it shows; each keeps its dot until it is
    // shown in the focus (_readOnPage).
    private HashSet<string> _freshNotices = [];
    // Those of _freshNotices shown in the focus, with the time each had then: their dot is gone, and on screen they are read for
    // good (Notice.Viewed, MarkReadOnPage). The unread list keeps them until it is chosen again, so that a row does not vanish
    // from under the pointer as it is clicked. A notice that came back unread (an update, a reminder) has a later time and its
    // dot again.
    private readonly Dictionary<string, DateTimeOffset> _readOnPage = new(StringComparer.Ordinal);
    private bool ReadOnPage(Notice notice) => _readOnPage.TryGetValue(notice.Id, out var at) && at == notice.ReceivedAt;
    private bool Fresh(Notice notice) => _freshNotices.Contains(notice.Id) && !ReadOnPage(notice);
    // The rows the page lists, with the revision each was built from, and what else the page was built from (see UpdateNoticeRows).
    // Time: the relative time the row shows, which Retime brings up to date in place (RowTime).
    private readonly List<(Notice Notice, int Revision, NoticeRowKey Key, string Time, FrameworkElement Row, Action<bool> Select, Action<DateTimeOffset> Retime)> _pageRows = [];
    private string _pageKey = "";
    // The settings, size and theme the page was last built for (NoticeLayout).
    private (DeckSettings? Settings, int Theme, double Width, double Height) _noticeLayout;
    // The empty page's text block, whose width follows the page's (FitNoticeLayout).
    private FrameworkElement? _pageEmpty;
    // A drag of the page's edges is being saved (FinishResize): the settings that come back are a copy of those the page was
    // fitted to during the drag, so it is not built again for them.
    private bool _noticeResizeSaved;

    // The coordinator's name for this panel: the main panel's stays the same when its monitor changes.
    internal string NoticeLane => _lead is null ? "main" : "display:" + (Display?.Id ?? "");
    // ui-2: nothing starts while the panel powers off; it draws back into the dot in sight (PowerOff ends a shown notice).
    internal bool CanShowNotices => IsVisible && !IsSuppressed && !_preview && !_poweringOff;
    // Arriving notices show on this panel: either switch of the profile it shows, "显示通知" under 展开外观 or the collapsed
    // notices' part (DeckSettings.NoticesOn).
    internal bool ShowsNewNotices => Settings.NoticesOn;
    private bool NoticeCovering => _noticeWindow?.Covering == true;

    private void SubscribeNotices()
    {
        if (_retiring || _noticesSubscribed || _app.Notices is null) return;
        _noticesSubscribed = true;
        ForgetNoticeFamilies();
        _app.Notices.Hub.Changed += ForgetNoticeFamilies;
        _app.Notices.Changed += NoticesChanged;
        // Hooks found installed or removed change whether the source filter offers "Agent".
        AgentHookPresence.Changed += NoticesChanged;
        SubscribeAgenda();
        SubscribeAgents();
        SubscribeSessions();
        _app.Notices.Icons.Loaded += NoticeIconLoaded;
        PrepareNoticeWindow();
    }

    // The first notice builds the notice window (its window, its theme's materials, its fonts), which took the UI thread tens of
    // milliseconds in the middle of the notice's own arrival (live check 10-28: 70 ms in the first notice, 8 to 26 ms in later
    // ones). It is built a few seconds after the panel has started, while nothing moves, with no window shown.
    private void PrepareNoticeWindow()
    {
        if (!Settings.NoticesOn || !_app.MemoryPlan.WarmAtStart) return;
        _prepareNoticeTimer?.Stop();
        var timer = _prepareNoticeTimer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.ApplicationIdle, Dispatcher) { Interval = TimeSpan.FromSeconds(6) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (ReferenceEquals(_prepareNoticeTimer, timer)) _prepareNoticeTimer = null;
            if (!_noticesSubscribed || _expanded || _booting || _bootWaiting || !CanShowNotices || !Settings.NoticesOn || !_app.MemoryPlan.WarmAtStart) return;
            if (_noticeWindow is null) (_noticeWindow = new IslandNotice(this, _app)).Prepare();
            if (_lead is null && _noticeFilter is null && !NoticeCovering)
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, PrepareNoticeControls);
        };
        timer.Start();
    }

    internal void ReleaseNoticePageState()
    {
        _questionForms.Clear();
        _replies.Clear();
        _noticeForm = null;
        _freshNotices.Clear();
        _readOnPage.Clear();
        _noticesStale = false;
        _noticesPrebuilt = false;
        _noticeSyncTimer?.Stop();
        _noticeBadgeState = null;
        _noticeStripIcons.Clear();
        _agentStripIcons.Clear();
    }

    internal void ReleaseNoticeWindowIfDisabled()
    {
        bool needed = Settings.NoticesOn || Settings.MusicTrackNotice && !TrackInPartPossible;
        if (needed) return;
        _prepareNoticeTimer?.Stop(); _prepareNoticeTimer = null;
        if (_noticeWindow is { Item: null } window) { window.Close(); _noticeWindow = null; }
    }

    internal void TrimNoticeWindowGpuCaches()
    {
        if (!_compactSnapshotFading) { _compactSnapshotRtb = null; _compactSnapshotKey = default; }
        _noticeWindow?.ReleaseGpuCaches();
    }

    private void CloseNotices()
    {
        if (_noticesSubscribed)
        {
            _app.Notices.Hub.Changed -= ForgetNoticeFamilies;
            _app.Notices.Changed -= NoticesChanged;
            _app.Notices.Icons.Loaded -= NoticeIconLoaded;
            AgentHookPresence.Changed -= NoticesChanged;
        }
        _noticesSubscribed = false;
        _prepareNoticeTimer?.Stop(); _prepareNoticeTimer = null;
        ReleaseNoticeFilterMeasurements();
        UnsubscribeAgenda();
        UnsubscribeAgents();
        UnsubscribeSessions();
        _noticesStale = false; _noticesPrebuilt = false;
        if (_app.Notices is not null) { _liveRows.Clear(); WatchPageLive(); }
        CancelCompactFade(restoreContent: false);
        _noticeWindow?.Close(); _noticeWindow = null;
        _compactSnapshotRtb = null; _compactSnapshotKey = default;
        _bootNotice?.Stop(); _noticeAfterBoot = null;
        _app.Notices?.DeckRetired(this);
    }

    // ----- The coordinator's steps for this panel -----

    internal void AttentionStarted(AttentionItem item)
    {
        switch (item.Kind)
        {
            case AttentionKind.Notice or AttentionKind.Summary:
                if (!CanShowNotices) { _app.Notices.Skip(this); return; }
                // ui-2: one that arrives while the panel boots (the summary of what came in while BrimDeck was quiet) waits for
                // the boot to play; covering the island then would hide the boot, and the island would show in the wrong shape.
                // Likewise while the panel is still closing: the notice would take the island's final shape in one frame and the
                // half-closed panel would vanish under it (N50-4).
                if (HoldsNotices) { ShowAfterBoot(item); return; }
                (_noticeWindow ??= new IslandNotice(this, _app)).Present(item);
                break;
            case AttentionKind.Track:
                // The title takes the whole island, shown as a notice is; the indicator has no room for words, so it shows nothing.
                // One that comes while the panel boots or closes waits for it, as a notice does.
                if (Collapsed.Style == CompactStyle.Line || !CanShowNotices || TrackContent() is not { } content) { _trackShown = false; _app.Notices.Skip(this); return; }
                _trackShown = true;
                // Set to the music part (MusicTrackNoticeInPart): the part's own words show the title in place of the lyric, in their
                // face and size, and the island keeps the width rules it has for them.
                if (TrackInPartPossible) { _trackInPart = true; RenderCompact(); FitCompactToContent(); break; }
                item.Payload = content;
                if (HoldsNotices) { ShowAfterBoot(item); return; }
                (_noticeWindow ??= new IslandNotice(this, _app)).Present(item);
                break;
        }
    }

    // A track change's title shows on the island (or waits for the boot to show it there).
    private bool _trackShown;
    // It shows as the music part's words (_trackShown too): set so, with the part showing words now (its middle text chosen and not
    // hidden while paused). Without them the title takes the whole island.
    private bool _trackInPart;
    private bool TrackInPartPossible => Settings.MusicTrackNoticeInPart && Settings.MusicText != CompactMusicText.None && Settings.ShowsMusic(EffectiveStyle)
        && !PausedHides(PausedMusicHide.Text);

    private TrackNoticeContent? TrackContent()
        => _mediaTrack is { Title.Length: > 0 } track ? new TrackNoticeContent(track.Title, track.Artist, _mediaCover) : null;

    internal void AttentionEnded(AttentionItem item)
    {
        switch (item.Kind)
        {
            case AttentionKind.Notice or AttentionKind.Summary:
                if (_noticeAfterBoot?.Key == item.Key) _noticeAfterBoot = null;
                _noticeWindow?.End(item);
                // Ended because the panel opened: no exit motion over the opening panel.
                if (_expanded) _noticeWindow?.Abort();
                break;
            case AttentionKind.Track:
                if (!_trackShown) break;
                _trackShown = false;
                if (_trackInPart) { _trackInPart = false; RenderCompact(); FitCompactToContent(); break; }
                if (_noticeAfterBoot?.Key == item.Key) _noticeAfterBoot = null;
                _noticeWindow?.End(item);
                if (_expanded) _noticeWindow?.Abort();
                break;
        }
    }

    internal void AttentionUpdated(AttentionItem item)
    {
        if (item.IsNotice && _noticeAfterBoot?.Key == item.Key) _noticeAfterBoot = item;
        else if (item.IsNotice) _noticeWindow?.Update(item);
        // The next song while the title of the one before still shows on the island: its words change in place.
        else if (item.Kind == AttentionKind.Track && _trackInPart) { RenderCompact(); FitCompactToContent(); }
        else if (item.Kind == AttentionKind.Track && _trackShown && TrackContent() is { } content)
        {
            item.Payload = content;
            if (_noticeAfterBoot?.Key == item.Key) _noticeAfterBoot = item; else _noticeWindow?.Update(item);
        }
    }

    private AttentionItem? _noticeAfterBoot;
    private System.Windows.Threading.DispatcherTimer? _bootNotice;
    // win2 P4: when the held notice started waiting. A boot that never ends (its clock replaced, frames stopped on a locked
    // session) holds it no longer than BootNoticeLimit; the notice then shows over whatever the island is.
    private long _bootNoticeSince;
    private const int BootNoticeLimit = 10_000;
    // When the panel's closing ends (SetExpanded); 0 when it is not closing.
    private long _collapseEnds;
    // A notice waits for the boot to play, for the panel to finish closing, and for the island to reach the width its content
    // last asked for: started during that move, the notice took the new width at once over an island still on its way there.
    // It also waits while this island is being moved (MovingIsland); only its sound plays meanwhile (NoticeCenter.Apply plays it
    // as the notice starts, and the loop of one that stays follows the lane, which still holds it). Other panels' islands are not held.
    private bool HoldsNotices => BootHoldsPointer || MovingIsland || Environment.TickCount64 < Math.Max(_collapseEnds, _contentResizeEnds);
    // From the double click that starts move mode until the island has settled where it was dropped, on another edge too
    // (MainWindow.Move.cs, MainWindow.Edge.cs). No limit applies: the notice shows once the move is over.
    // Resizing the collapsed island holds notices the same way (BeginResize).
    private bool MovingIsland => _moveArmed || _moveOverlay is not null || _edgeClearing || _edgeArriving || Resizing && _resizeCompact;

    // Shows the item once the boot has played and the panel has closed; ended or updated meanwhile (AttentionEnded,
    // AttentionUpdated), the latest wins.
    private void ShowAfterBoot(AttentionItem item)
    {
        _noticeAfterBoot = item;
        if (_bootNotice is null)
        {
            _bootNotice = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Normal, Dispatcher);
            _bootNotice.Tick += (_, _) =>
            {
                long now = Environment.TickCount64;
                // A move has no known end: the next look is in 100 ms, however long it has lasted, and the limit counts from its end
                // (the island dropped on another edge then still reaches its width there).
                if (MovingIsland && _noticeAfterBoot is not null) { _bootNoticeSince = now; _bootNotice.Interval = TimeSpan.FromMilliseconds(100); return; }
                if (HoldsNotices && _noticeAfterBoot is not null && now - _bootNoticeSince < BootNoticeLimit)
                {
                    // Once the boot has started (or the closing) its end is known: the next look is then, not every 100 ms.
                    _bootNotice.Interval = BootNoticeWait(now);
                    return;
                }
                _bootNotice.Stop();
                if (_noticeAfterBoot is not { } waiting) return;
                _noticeAfterBoot = null;
                if (!CanShowNotices || _expanded) { _app.Notices.Skip(this); return; }
                (_noticeWindow ??= new IslandNotice(this, _app)).Present(waiting);
            };
        }
        if (!_bootNotice.IsEnabled) _bootNoticeSince = Environment.TickCount64;
        _bootNotice.Interval = BootNoticeWait(Environment.TickCount64);
        _bootNotice.Start();
    }

    // Until the boot's or the closing's end, or a short look while the boot still waits for an idle dispatcher (Boot), never
    // past the limit.
    private TimeSpan BootNoticeWait(long now)
    {
        long ends = Math.Max(_bootEnds, Math.Max(_collapseEnds, _contentResizeEnds));
        long wait = _bootWaiting || ends <= now ? 100 : ends - now + 1;
        return TimeSpan.FromMilliseconds(Math.Clamp(wait, 1, Math.Max(1, _bootNoticeSince + BootNoticeLimit - now)));
    }

    // While a notice covers the island, the island itself is not drawn (see IslandNotice.Present and Finish). A notice that has
    // gone back into the island (reveal) leaves it without content; the island's own content then lands as it does when the
    // panel closes (SetExpanded's compact track), instead of appearing all at once.
    // ui-2: being covered is its own state, shown through HoverZone's Visibility; the boot and the power-off own its Opacity.
    // The island shows only when both allow it, and neither undoes the other.
    private bool _islandCovered, _compactFaded;
    // Whether a notice covers the island now (IslandNotice.Begin covers it once, for a notice that follows another too).
    internal bool IslandCovered => _islandCovered;
    internal void SetIslandCovered(bool covered, bool reveal = false, bool instantReveal = false)
    {
        bool wasCovered = _islandCovered;
        _islandCovered = covered;
        if (covered) { CancelCompactFade(restoreContent: false); RowLayer.Check(this); }
        HoverZone.Visibility = covered ? Visibility.Hidden : Visibility.Visible;
        // A notice over the island offers no resize handles: they would resize the island underneath it (UpdateGrips).
        if (wasCovered != covered) UpdateGrips();
        if (covered) return;
        if (wasCovered && !_expanded && SurfaceOnScreen) RefreshCompactCounts();
        // The width the content asked for while the notice showed (FitCompactToContent) is taken once this call is done: it is
        // reached from inside SetExpanded (the panel opening over the notice) and ApplySettings, which a fit must not run within.
        if (_fitAfterNotice) Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, FitCompactToContent);
        bool faded = _compactFaded;
        _compactFaded = false;
        // The island's own content faded out for the notice (FadeIslandContent / HoldIslandContent) comes back: fade a single
        // 1:1 snapshot of IslandContent (Compact + music wash) instead of animating Compact.Opacity across 100+ live elements in
        // software rendering, which allocated full-width offscreen surfaces and re-rasterized every child at display refresh rate.
        bool fade = faded && reveal && !instantReveal && Soft.Enabled && !_expanded && !_poweringOff && !BootHoldsPointer;
        if (fade)
        {
            if (CanSnapshotCompactFade())
            {
                if (wasCovered || faded) SyncMusicWash(instant: true);
                if (TryStartCompactSnapshotFade(0, 1, IslandNotice.FadeIn, Soft.Out, null, captureFresh: true)) return;
                if (_musicWash is { } wash) Soft.Glide(wash, OpacityProperty, 0, false);
            }
            if (wasCovered || faded) SyncMusicWash(instant: false);
            Animate(Compact, OpacityProperty, 1, IslandNotice.FadeIn, new Track(0, 1), Soft.Out);
            return;
        }
        CancelCompactFade(restoreContent: false);
        // The music's backdrop, faded with the content (FadeIslandContent) or held back while the island was covered (SyncMusicWash),
        // follows the music as it is now: a cover that loaded meanwhile shows as well.
        if ((wasCovered || faded) && !_expanded) SyncMusicWash(instant: instantReveal);
        if (!faded) return;
        SetImmediate(Compact, OpacityProperty, 1d);
    }

    // The panel opens over a notice that sprang to a width of its own (IslandNotice.CoveringWidth): the island takes that width,
    // round the same middle, so that the panel grows from the island as it showed. Its own content, faded for the notice, stays
    // out: it would show for the first frames at a width it was not laid out for.
    private void TakeNoticeWidth(double width)
    {
        double from = Island.ActualWidth;
        if (!(width > 0) || !double.IsFinite(width) || !(from > 0) || Math.Abs(width - from) < .5) return;
        CancelCompactFade(restoreContent: false);
        double left = Math.Clamp(HoverZone.Margin.Left + (from - width) / 2, 0, Math.Max(0, FrameWidth - width));
        SetImmediate(Island, WidthProperty, width);
        SetImmediate(HoverZone, MarginProperty, new Thickness(left, 0, 0, 0));
        SetImmediate(Compact, OpacityProperty, 0d);
    }

    private System.Windows.Media.Imaging.RenderTargetBitmap? _compactSnapshotRtb;
    private (int W, int H, int DpiQ) _compactSnapshotKey;
    private Image? _compactFadeImage;
    private int _compactFadeGen;
    private bool _compactSnapshotFading;
    private double _compactFadeTarget;
    private long _compactFadeEnds;

    private bool CanSnapshotCompactFade() =>
        !_frame.Across && CompactScale.ScaleX == 1 && CompactScale.ScaleY == 1
        && Island.ActualWidth > 0 && Island.ActualHeight > 0;

    private bool TryStartCompactSnapshotFade(double from, double to, int durationMs, System.Windows.Media.Animation.IEasingFunction easing, Action? done, bool captureFresh)
    {
        if (!CanSnapshotCompactFade()) return false;
        double dpi = VisualTreeHelper.GetDpi(Island).DpiScaleX;
        if (!(dpi > 0)) return false;

        Image? image = _compactFadeImage;
        System.Windows.Media.Imaging.BitmapSource? snap = !captureFresh && image?.Source is System.Windows.Media.Imaging.BitmapSource existing
            ? existing
            : CaptureCompactSnapshot(dpi);
        if (snap is null) return false;

        if (image is null)
        {
            image = new Image
            {
                IsHitTestVisible = false,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Stretch = Stretch.None,
                SnapsToDevicePixels = true,
                Visibility = Visibility.Collapsed,
            };
            RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.NearestNeighbor);
            IslandContent.Children.Add(image);
            _compactFadeImage = image;
        }

        int gen = ++_compactFadeGen;
        _compactSnapshotFading = true;
        _compactFadeTarget = to;
        _compactFadeEnds = Environment.TickCount64 + Math.Max(1, durationMs);

        SetImmediate(Compact, OpacityProperty, 0d);
        if (_musicWash is { } wash) Soft.Glide(wash, OpacityProperty, 0, false);

        image.Source = snap;
        image.Visibility = Visibility.Visible;
        SetImmediate(image, OpacityProperty, from);

        var anim = new System.Windows.Media.Animation.DoubleAnimation
        {
            From = from,
            To = to,
            Duration = TimeSpan.FromMilliseconds(Math.Max(1, durationMs)),
            EasingFunction = easing,
        };
        IslandNotice.LimitFrames(anim);
        anim.Completed += (_, _) =>
        {
            if (gen != _compactFadeGen) return;
            _compactSnapshotFading = false;
            image.BeginAnimation(OpacityProperty, null);
            image.Visibility = Visibility.Collapsed;
            image.Source = null;
            if (to >= 0.999)
            {
                SetImmediate(Compact, OpacityProperty, 1d);
                if (!_expanded) SyncMusicWash(instant: true);
            }
            done?.Invoke();
        };
        image.BeginAnimation(OpacityProperty, anim, System.Windows.Media.Animation.HandoffBehavior.SnapshotAndReplace);
        return true;
    }

    private void CancelCompactFade(bool restoreContent, bool handOffFade = false)
    {
        if (!_compactSnapshotFading) return;
        double current = _compactFadeImage?.Opacity ?? _compactFadeTarget;
        double target = _compactFadeTarget;
        int remaining = (int)Math.Max(0, _compactFadeEnds - Environment.TickCount64);
        ++_compactFadeGen;
        _compactSnapshotFading = false;
        if (_compactFadeImage is { } image)
        {
            image.BeginAnimation(OpacityProperty, null);
            image.Visibility = Visibility.Collapsed;
            image.Source = null;
        }
        if (!restoreContent) return;
        if (handOffFade && target >= 0.999 && remaining > 16 && !_expanded && Soft.Enabled)
        {
            SetImmediate(Compact, OpacityProperty, current);
            Animate(Compact, OpacityProperty, 1, remaining, new Track(0, 1), Soft.Out);
            SyncMusicWash(instant: false);
        }
        else
        {
            SetImmediate(Compact, OpacityProperty, current);
            if (current > 0.01 && !_expanded) SyncMusicWash(instant: true);
        }
    }

    internal System.Windows.Media.Imaging.BitmapSource? CaptureCompactSnapshot(double dpi)
    {
        if (_expanded || _poweringOff || BootHoldsPointer || Collapsed.Style == CompactStyle.Line
            || Compact.Visibility != Visibility.Visible || Island.ActualWidth <= 0 || Island.ActualHeight <= 0 || !(dpi > 0))
            return null;
        if (_islandCovered || SurfaceOnScreen) RefreshCompactCounts();
        if (_islandCovered && _compactClock is not null) _compactClock.Time = DateTime.Now;
        var fadeImg = _compactFadeImage;
        bool hideFade = fadeImg is { Visibility: Visibility.Visible };
        double prevCompact = Compact.Opacity;
        var wash = _musicWash is { Visibility: Visibility.Visible } ? _musicWash : null;
        double prevWash = wash?.Opacity ?? 0;
        double washTarget = wash is not null && MusicWashWanted ? MusicWashTargetOpacity(MusicWashMode) : 0;
        bool needCompactRestore = prevCompact < 0.999;
        bool needWashAdjust = wash is not null && washTarget > 0 && Math.Abs(prevWash - washTarget) > 0.005;
        try
        {
            // The picture is of the row as WPF draws it: what the row's layer draws (RowLayer) goes back to WPF first.
            RowLayerBack(400);
            if (hideFade) fadeImg!.Visibility = Visibility.Collapsed;
            if (needCompactRestore) SetImmediate(Compact, OpacityProperty, 1d);
            if (needWashAdjust) Soft.Glide(wash!, OpacityProperty, washTarget, false);
            if (!IslandContent.IsMeasureValid || !IslandContent.IsArrangeValid || !Compact.IsMeasureValid || !Compact.IsArrangeValid)
                IslandContent.UpdateLayout();
            int pxW = Math.Max(1, (int)Math.Ceiling(Island.ActualWidth * dpi));
            int pxH = Math.Max(1, (int)Math.Ceiling(Island.ActualHeight * dpi));
            int dpiQ = (int)Math.Round(dpi * 100);
            if (_compactSnapshotRtb is null || _compactSnapshotKey != (pxW, pxH, dpiQ))
            {
                _compactSnapshotRtb = new System.Windows.Media.Imaging.RenderTargetBitmap(pxW, pxH, 96 * dpi, 96 * dpi, PixelFormats.Pbgra32);
                _compactSnapshotKey = (pxW, pxH, dpiQ);
            }
            else
            {
                _compactSnapshotRtb.Clear();
            }
            _compactSnapshotRtb.Render(IslandContent);
            return _compactSnapshotRtb;
        }
        finally
        {
            if (hideFade && _compactSnapshotFading) fadeImg!.Visibility = Visibility.Visible;
            bool keepHidden = _compactFaded || _compactSnapshotFading;
            if (needCompactRestore || keepHidden)
                SetImmediate(Compact, OpacityProperty, keepHidden ? prevCompact : 1d);
            if (needWashAdjust || (wash is not null && keepHidden))
                Soft.Glide(wash!, OpacityProperty, !keepHidden && washTarget > 0 ? washTarget : prevWash, false);
        }
    }

    // The rebound fades in a snapshot while the live row stays hidden. If no snapshot is available,
    // SetIslandCovered fades in the live row when the notice leaves.
    internal void HoldIslandContent()
    {
        if (_expanded || _poweringOff || BootHoldsPointer || !Soft.Enabled || Compact.Visibility != Visibility.Visible || Collapsed.Style == CompactStyle.Line) return;
        CancelCompactFade(restoreContent: false);
        _compactFaded = true;
        SetImmediate(Compact, OpacityProperty, 0d);
        RowLayer.Check(this);
        if (_musicWash is { } wash) Soft.Glide(wash, OpacityProperty, 0, false);
    }

    // The island's own content fades out before a notice takes the island, so the notice's words come in after it rather than over
    // it; done follows once it has gone (at once when nothing fades: the indicator has no content, an open panel, no animations).
    internal void FadeIslandContent(Action done, int durationMs = IslandNotice.FadeOut)
    {
        if (_expanded || _poweringOff || BootHoldsPointer || !Soft.Enabled || Compact.Visibility != Visibility.Visible || Collapsed.Style == CompactStyle.Line) { done(); return; }
        _compactFaded = true;
        RowLayer.Check(this);
        int ms = Math.Max(1, durationMs);
        if (_compactSnapshotFading && _compactFadeImage is { Visibility: Visibility.Visible, Source: not null } existing)
        {
            if (TryStartCompactSnapshotFade(existing.Opacity, 0, ms, Soft.InOut, done, captureFresh: false)) return;
            CancelCompactFade(restoreContent: true);
        }
        else if (TryStartCompactSnapshotFade(Compact.Opacity, 0, ms, Soft.InOut, done, captureFresh: true))
        {
            return;
        }
        if (_musicWash is { Visibility: Visibility.Visible } wash && wash.Opacity > 0)
            Soft.Glide(wash, OpacityProperty, 0, true, Math.Max(50, durationMs), .02);
        Animate(Compact, OpacityProperty, 0, ms, new Track(0, 1), Soft.InOut, done);
    }

    // The island moved or changed style, or the theme changed: a shown notice follows.
    private void NoticesLayoutChanged() => _noticeWindow?.Refresh();

    // The notices hotkey with a notice on this panel: its details take the keyboard.
    internal bool NoticeKeyboard()
    {
        if (_noticeWindow?.Item is null) return false;
        _noticeWindow.EnterKeyboard();
        return true;
    }

    internal void OpenClipboardPage(bool byKey = true)
    {
        if (!DeckPages.Shown(Settings, DeckPage.Clipboard)) { OpenFromHotkey(byKey: byKey); return; }
        _shelfFront = ShelfSide.Clipboard;
        if (_expanded) { SelectPage(DeckPage.Clipboard); RenderShelf(); return; }
        SelectPage(DeckPage.Clipboard, remember: false);
        if (_shelfStale || ShelfContent.Children.Count == 0 || _shelfBuiltFront != ShelfSide.Clipboard) RenderShelf();
        _keepPageOnOpen = true;
        try { OpenFromHotkey(byKey: byKey); } finally { _keepPageOnOpen = false; }
    }

    // Opens the panel on the notices page, as the expand hotkey opens it: it stays open until the pointer has been in it.
    // byKey: the notices hotkey, rather than the pointer resting on a notice on the island. focus: the notice to put in front.
    internal void OpenNoticesPage(bool byKey = true, string? focus = null)
    {
        if (!DeckPages.Shown(Settings, DeckPage.Notices)) return;
        if (focus is not null) _noticeFocus = focus;
        // The notice opened for is listed whatever the filters (SettleNoticeFocus), and the list moves to it.
        _openingFocus = focus;
        try
        {
            if (_expanded) { SelectPage(DeckPage.Notices); if (focus is not null) RenderNotices(fresh: true); return; }
            // Keep the layout and any rows prepared on approach. ShowNoticesOnOpening
            // still checks the new focus, even when the page hasn't changed.
            if (_page != DeckPage.Notices) SelectPage(DeckPage.Notices, remember: false);
            // Opening marks the list seen before it draws the page (SetExpanded): marked here afterwards, the page was built a second
            // time in the middle of the opening.
            _keepPageOnOpen = true;
            try { OpenPanel(byKey); } finally { _keepPageOnOpen = false; }
        }
        finally { _openingFocus = null; }
    }

    // The notice the page is being opened for (OpenNoticesPage), while it opens.
    private string? _openingFocus;

    // The page comes into view: the notice picked last stays in front while the list shows it, else the newest leads
    // (NoticePageFocus.Settle).
    private void SettleNoticeFocus()
    {
        var center = _app.Notices;
        SettleFamily(center);
        // Where the picked notice's row stands: its session's row for an agent's notice, its conversation's row for a chat's.
        List<Notice>? listed = null;
        int Row(Notice notice)
        {
            listed ??= Listed(center);
            var shown = SessionOfHook(notice, PageSessions()) is { } session ? SessionNotice(session) : notice;
            string conversation = Conversation(shown);
            return listed.FindIndex(n => Conversation(n) == conversation);
        }
        // A session picked in the list (its row's key, not a notice's id) stays in front by the same rule: while its row is on the
        // list's first page, which lists it only while the filters show it.
        if (_noticeFocus is { } key && _openingFocus != key && PageSessions().TryGetValue(key, out var pickedSession))
        {
            if (Row(SessionNotice(pickedSession)) is < 0 or >= NoticePageFocus.PageRows) _noticeFocus = null;
            return;
        }
        var (picked, filter) = NoticePageFocus.Settle(center.Hub.Notices, _noticeFocus, _openingFocus, NoticeFilter, _freshNotices, Row);
        _noticeFocus = picked;
        // Opening for a notice the family chosen does not list moves to "全部", whose own "未读" is turned off as Settle turned the
        // family's off: when that notice is not unread.
        if (filter.Family != _noticeFamily) { _noticeFamily = filter.Family; if (picked is not null && !_freshNotices.Contains(picked)) NoticeUnread = false; }
        else NoticeUnread = filter.UnreadOnly;
        // A search that would hide the notice the panel opened for closes.
        if (filter.Query != NoticeQuery) ResetNoticeSearch();
    }

    // The page has come into view: the list moves to the selected row when it lies below what the list shows from its top
    // (NoticePageFocus.Offset). The page built while the panel is closed moves there at once (now), laid out while hidden, so
    // that the opening only shows it: moved as the panel opened, the layout and the rows coming into view held its first frames.
    // A page built as the panel opens moves once laid out at its full size.
    private bool _listAtFocus;
    private void ScrollListToFocus(bool now = false)
    {
        _listAtFocus = false;
        if (_pageScroll is not { } scroll || _rowsFocus is not { } focus) return;
        string conversation = Conversation(focus);
        if (_pageRows.FirstOrDefault(r => Conversation(r.Notice) == conversation).Row is not { } row) return;
        void Move()
        {
            if (!ReferenceEquals(_pageScroll, scroll) || scroll.Content is not Visual list || !row.IsDescendantOf(list)) return;
            scroll.UpdateLayout();
            if (scroll.ViewportHeight <= 0) return;
            double top = row.TransformToAncestor(list).Transform(new Point()).Y;
            double offset = NoticePageFocus.Offset(top, row.ActualHeight, scroll.ViewportHeight, FadeHeight);
            if (offset > 0) { scroll.ScrollToVerticalOffset(offset); if (now) scroll.UpdateLayout(); }
            _listAtFocus = true;
        }
        if (now) Move(); else Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, Move);
    }

    private void NoticesPage_Click(object sender, RoutedEventArgs e) => SelectPage(DeckPage.Notices);

    // The page is on screen: a notice is read once it has been shown in the focus, with the rest of its conversation (a coding
    // agent's notices with their session); the others stay unread, with their dots, on the collapsed count and on the page switch,
    // until then.
    private void NoticesPageShown()
    {
        AgentHookPresence.Refresh(Settings.AgentHarnessesFound, Dispatcher);
        TakeFreshNotices();
        ResetNoticePages();
        SettleNoticeFocus();
        if (_preview) return;
        var center = _app.Notices;
        // Marked before the page is built (SelectPage, SetExpanded): the change arrives while another page still shows, or within
        // the opening, which draws the page once.
        MarkReadOnPage(center, FocusedNotice(center), onScreen: true);
        // A page built while the panel was closed marked the notice it put in front without reading it; one in front now has been
        // read just above, any other was never shown.
        foreach (var id in _readOnPage.Where(r => center.Hub.Find(r.Key) is { Viewed: false } n && n.ReceivedAt == r.Value).Select(r => r.Key).ToList())
            _readOnPage.Remove(id);
    }

    // Notices that arrived, or came back unread, while the page shows: unread on it too, with a dot until shown in the focus.
    private void TakeArrivals(NoticeCenter center)
    {
        if (center.Hub.UnviewedCount == 0) return;
        foreach (var notice in center.Hub.Notices)
            if (!notice.Viewed) _freshNotices.Add(notice.Id);
    }

    // The unread notices as the page and the collapsed row count them: each notice, but a coding agent's notices once for their
    // session, which the page lists in their place (MainWindow.NoticeSessions.cs).
    private int UnreadCount(NoticeHub hub)
    {
        if (hub.UnviewedCount == 0) return 0;
        var sessions = PageSessions();
        if (sessions.Count == 0) return hub.UnviewedCount;
        int count = 0;
        HashSet<string>? counted = null;
        foreach (var notice in hub.Notices)
        {
            if (notice.Viewed) continue;
            if (SessionOfHook(notice, sessions) is not { } session || (counted ??= new(StringComparer.Ordinal)).Add(SessionNoticeKey(session))) count++;
        }
        return count;
    }

    // The notices not seen yet. While they are the same notices the set stays the same, with what of it was read on the page, so
    // a page built for them while the panel was closed (PrebuildNotices) is still what the opening shows.
    private void TakeFreshNotices()
    {
        var fresh = _app.Notices.Hub.Notices.Where(n => !n.Viewed).Select(n => n.Id).ToHashSet();
        if (_freshNotices.SetEquals(fresh)) return;
        _freshNotices = fresh;
        _readOnPage.Clear();
    }

    // ----- Building the page on pointer approach while the panel is closed -----
    //
    // Building the notices page on the first frame of an opening held that frame for 70 to 270 ms (ReadmeMedia notice-perf,
    // 2026-11-25), while rebuilding it on a background timer after every notice and every minute across all monitors pulled
    // tens of MB back into the working set while the user was not interacting with the island. While collapsed, changes only
    // mark the page stale; when the pointer enters a single island's approach halo, only that monitor builds its notices page
    // at background priority ahead of expanding (QueueApproachPrebuild).

    // The page on screen was built while the panel was closed, and has not been shown since.
    private bool _noticesPrebuilt, _noticesStale;
    private bool NeedsNoticesApproachPrebuild =>
        _noticesStale && !_expanded && !_preview && CurrentPage == DeckPage.Notices && _app.Notices is not null && DeckPages.Shown(Settings, DeckPage.Notices);

    private void PrebuildNotices()
    {
        if (_expanded || _preview || CurrentPage != DeckPage.Notices || _app.Notices is null || !DeckPages.Shown(Settings, DeckPage.Notices)) return;
        _noticesStale = false;
        // What the opening resets (NoticesPageShown), without marking anything seen.
        TakeFreshNotices();
        ResetNoticePages();
        SettleNoticeFocus();
        if (_noticesPrebuilt && NoticesContent.Visibility == Visibility.Visible && FitNoticeLayout() && UpdateNoticeRows()) return;
        // The page the panel showed as it closed, at the top again (ShowKeptNotices).
        if (!ShowKeptNotices(now: true))
        {
            RenderNotices(fresh: true);
            ScrollListToFocus(now: true);
        }
        _noticesPrebuilt = true;
    }

    // The panel opens on the notices page: the page built while it was closed shows when it is still what the page shows,
    // otherwise the page is built now.
    private void ShowNoticesOnOpening()
    {
        NoticesPageShown();
        bool ready = _noticesPrebuilt && NoticesContent.Visibility == Visibility.Visible && FitNoticeLayout() && UpdateNoticeRows();
        _noticesPrebuilt = false;
        _noticesStale = false;
        // Opened again before the page was built after the closing: the page it showed then, at the top again (ShowKeptNotices).
        if (!ready && ShowKeptNotices()) { WatchPageLive(); return; }
        if (!ready) { RenderNotices(fresh: true); return; }
        // What RenderNotices does only for a page on screen.
        WatchPageLive();
        // Moved to the selected row while the panel was closed (PrebuildNotices), unless the page could not be laid out then.
        if (!_listAtFocus) ScrollListToFocus();
    }

    // The panel closed: mark the page stale so the next pointer approach or opening resets it to the top without a background
    // rebuild while idle.
    private void NoticesPanelClosed()
    {
        ResetNoticeSearch();
        ResetSessionPlaces();
        _noticesStale = true;
        _noticesPrebuilt = false;
    }

    private void NoticesChanged()
    {
        // NoticeCenter sometimes forwards the change inside its own Hub.Changed handler,
        // before our immediate invalidation runs. Later burst updates are forwarded together.
        ForgetNoticeFamilies();
        int? unread = _app.Notices is { } center ? UnreadCount(center.Hub) : null;
        UpdateNoticeBadge(unread);
        NoticeStripChanged(unread);
        if (!_expanded) { _noticesStale = true; return; }
        if (CurrentPage != DeckPage.Notices || _noticesRenderQueued) return;
        // Several changes in a row (a burst, icons arriving) are drawn once.
        _noticesRenderQueued = true;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
        {
            // What arrived is unread on the page too (TakeArrivals).
            bool showing = _expanded && CurrentPage == DeckPage.Notices;
            if (showing && !_preview) TakeArrivals(_app.Notices);
            _noticesRenderQueued = false;
            if (showing && !UpdateNoticeRows()) RenderNotices();
        });
    }

    // What the page shows besides its rows; a change of it builds the whole page again. The query is not in it: typing builds
    // only the list (ChangeNoticeList), whose rows UpdateNoticeRows compares. Nor is what was new as the page came into view
    // (_freshNotices): it decides which rows have a dot, which their keys hold (RowKey), and which rows the unread list holds,
    // which UpdateNoticeRows compares; in the key, the page coming back into view after new notices had been seen was built whole.
    private string NoticePageKey(NoticeCenter center) => NoticePageKey(center, FocusedNotice(center));
    private string NoticePageKey(NoticeCenter center, Notice? focus) => string.Join('|', center.Paused, center.Quiet, center.Epoch, NoticeUnread, _sessionRank, focus?.Id,
        Loc.Language, center.WindowsState, DateTime.Today, _noticeSyncSaid,
        _noticeFamily, string.Join(',', ShownFamilies(center)), _turnsOf, _turnShown);

    // The sync button's state: what the page says in place of the day's count while it syncs and for a few seconds after.
    private string? _noticeSyncSaid;
    private bool _noticeSyncing;
    private System.Windows.Threading.DispatcherTimer? _noticeSyncTimer;
    private static readonly TimeSpan NoticeSyncSaidFor = TimeSpan.FromSeconds(4);

    // Makes the notices from Windows' notification center match it: those gone from it are deleted, those missing are added.
    // Notices of other sources stay (NoticeCenter.SyncWindowsAsync).
    private async Task SyncWindowsNotices()
    {
        if (_noticeSyncing || _app.Notices is not { } center) return;
        _noticeSyncing = true;
        _noticeSyncTimer?.Stop();
        ShowNoticeSync(Loc.T("正在同步 Windows 通知…", "Syncing Windows notifications…"));
        try
        {
            var (status, removed, added) = await center.SyncWindowsAsync();
            ShowNoticeSync(status switch
            {
                NoticeCenter.WindowsSyncStatus.Done when removed == 0 && added == 0 => Loc.T("已与 Windows 通知一致", "Already matches Windows notifications"),
                NoticeCenter.WindowsSyncStatus.Done => Loc.T($"已同步：删除 {removed} 条，补充 {added} 条", $"Synced: {removed} removed, {added} added"),
                NoticeCenter.WindowsSyncStatus.NoAccess => Loc.T("未获得读取 Windows 通知的权限", "No access to Windows notifications"),
                NoticeCenter.WindowsSyncStatus.Off => Loc.T("未接收 Windows 应用通知", "Not receiving Windows notifications"),
                _ => Loc.T("同步失败，请稍后再试", "Sync failed; try again later")
            });
        }
        finally { _noticeSyncing = false; }
        HoldNoticeSaid();
    }

    // What the page says in place of the count (a sync's or a clearing's result) stays for NoticeSyncSaidFor, then the count returns.
    private void HoldNoticeSaid()
    {
        _noticeSyncTimer ??= new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Normal, Dispatcher) { Interval = NoticeSyncSaidFor };
        _noticeSyncTimer.Tick -= NoticeSyncSaidEnded; _noticeSyncTimer.Tick += NoticeSyncSaidEnded;
        _noticeSyncTimer.Stop();
        _noticeSyncTimer.Start();
    }

    private void NoticeSyncSaidEnded(object? sender, EventArgs e)
    {
        _noticeSyncTimer?.Stop();
        ShowNoticeSync(null);
    }

    private void ShowNoticeSync(string? said)
    {
        _noticeSyncSaid = said;
        if (_expanded && CurrentPage == DeckPage.Notices) RenderNotices();
    }

    // What the page's frame was built for: the settings (each change replaces them), its size and the theme.
    private (DeckSettings? Settings, int Theme, double Width, double Height) NoticeLayout()
        => (Settings, PanelTheme.Generation, ContentCanvas.Width, ContentCanvas.Height);

    // RenderUsage on the notices page (N50-2). Closed, the page is built a while later (PrebuildNotices), or as the panel opens
    // (SetExpanded) with what arrived meanwhile. Open with the page already on screen for the same theme, a data refresh or the minute's tick
    // builds it again only when what it shows changed, and a new size only fits it (FitNoticeLayout).
    private void RenderNoticesPage()
    {
        if (!_expanded && !_preview) { _noticesStale = true; _noticesPrebuilt = false; return; }
        // The clock's words may change width with the minute: the header's filter fits the room again.
        if (NoticesContent.Visibility == Visibility.Visible && FitNoticeLayout() && UpdateNoticeRows()) { RefreshStatus(); RenderNoticeToolbar(); return; }
        bool arriving = NoticesContent.Visibility != Visibility.Visible;
        if (arriving && ShowKeptNotices()) return;
        RenderNotices(fresh: arriving);
    }

    // The page switch comes back to the notices page: the page built when it was last shown is shown again while it still lists
    // the same notices with the same one in front, brought up to date in place (UpdateNoticeRows), as a page built as it comes into
    // view would show it: the focus's words and the list at their top, the list then moved to the selected row. Built whole on
    // every switch, the page held the switch's first frame for about 100 ms and its rows went on being built during the switch's
    // motion for another 200 to 400 ms (ReadmeMedia page-switch-perf, 2026-11-30: 104 notices today, a chat of 32 in front); the
    // other pages keep what they built. A page that would have more rows built again than a build makes at once (InitialNoticeRows)
    // is built whole. The panel opening on the page and the page built again after the panel closed (PrebuildNotices) keep it the
    // same way: only a page built while the panel was closed was kept there, so the page was built whole on every opening sooner
    // than the build after the closing, and that build was whole after every closing.
    private bool ShowKeptNotices(bool now = false)
    {
        if (!KeepNoticesPage()) return false;
        ScrollListToFocus(now);
        return true;
    }

    // The page built earlier, brought up to date in place and back at the top of its focus and its list, as a page built as it
    // comes into view; false when it is to be built whole.
    private bool KeepNoticesPage()
    {
        var center = _app.Notices;
        if (center is null || _pageScroll is null || NoticesContent.Children.Count != 2 || _turnsOf is not null) return false;
        _noticesPrebuilt = false; _listAtFocus = false; _scrollToFocusPending = false;
        // What RenderNotices does for a page coming into view.
        ResetSessionPlaces();
        SubscribeNotices();
        RefreshStatus();
        ShowPageContent(DeckPage.Notices);
        ModelToolbar.Visibility = Visibility.Collapsed; ApplicationPages.Visibility = Visibility.Collapsed; ClockLabel.Visibility = Visibility.Visible;
        ApplyPageHeader(PanelHeader.ForPanel(ContentCanvas.Height));
        NoticesContent.Margin = PageMargin;
        if (!FitNoticeLayout()) return false;
        if (!UpdateNoticeRows(InitialNoticeRows)) return false;
        RenderNoticeToolbar();
        _focusScroll?.ScrollToTop();
        _pageScroll?.ScrollToTop();
        return true;
    }

    // Whether the page on screen was built for these settings and this theme, and fits it to a new size if that is all that
    // changed: its two columns share the width by proportion, so a drag of the panel's edges only fits the header and the margins.
    private bool FitNoticeLayout()
    {
        var layout = NoticeLayout();
        if (_noticeLayout == layout) return true;
        bool sameSettings = ReferenceEquals(_noticeLayout.Settings, layout.Settings) || _noticeResizeSaved;
        if (!sameSettings || _noticeLayout.Theme != layout.Theme) return false;
        ApplyPageHeader(PanelHeader.ForPanel(ContentCanvas.Height));
        NoticesContent.Margin = PageMargin;
        if (_pageEmpty is { } empty) empty.MaxWidth = EmptyWidth;
        _noticeLayout = layout;
        RenderNoticeToolbar();
        return true;
    }

    // Brings the page on screen up to date in place while it lists the same notices in the same order with the same notice in
    // front: a row whose words changed (a relative time moved on, a notice was read) is built again where it is, and so is the
    // focus column. False when the page needs building whole. The minute's tick built the whole page again whenever a relative
    // time moved on: at the top of the list it came back with only its first rows, and the scroll bar grew long and shrank as
    // the rest arrived. most: false, without building anything, when more rows than this would be built again.
    private bool UpdateNoticeRows(int most = int.MaxValue)
    {
        var center = _app.Notices;
        if (NoticeFormKeepsPage(center) || QuestionFormKeepsPage(center) || ReplyKeepsPage(center)) return true;
        SettleFamily(center);
        var focus = FocusedNotice(center);
        if (_pageKey != NoticePageKey(center, focus)) return false;
        // The conversation in front has been read, as a build marks it (RenderNotices): what was new may have changed since.
        MarkReadOnPage(center, focus);
        // The rows shown (built, or still to build) are the same notices in the same order.
        var listed = Listed(center);
        if (!ShownRows(listed, focus, null).SequenceEqual(_pageListed, ReferenceEqualityComparer.Instance)) return false;
        _moreNoticeRows = listed.Count > _pageListed.Count;
        var now = DateTimeOffset.UtcNow;
        bool focusChanged = _focusKey != FocusKey(focus, now);
        if (focusChanged && (focus is null || NoticesContent.Children.Count != 2)) return false;
        // A row whose relative time alone moved on ("8 分钟前" to "9 分钟前") takes its new time in place and is not counted: within
        // an hour of their arrival every row's time changes each minute, so a page coming back into view a minute later had all of
        // them to build again, more than InitialNoticeRows, and was built whole on every switch.
        var changed = new List<int>();
        for (int i = 0; i < _pageRows.Count; i++)
        {
            var (notice, revision, key, _, _, _, _) = _pageRows[i];
            if (notice.Revision != revision || RowKey(notice, now) != key) changed.Add(i);
        }
        if (changed.Count > most) return false;
        foreach (int i in changed) RebuildRow(i, now);
        for (int i = 0; i < _pageRows.Count; i++) RetimeRow(i, now);
        if (focusChanged) SwapFocusColumn(focus!, center, now, keepPlace: true);
        else RetimeFocus(now);
        UpdateLiveLines(now);
        WatchPageLive();
        _refreshAllRead?.Invoke();
        return true;
    }

    // Builds a row of the list again where it stands, the keyboard kept on it.
    private void RebuildRow(int index, DateTimeOffset now)
    {
        var (notice, _, _, _, row, _, _) = _pageRows[index];
        if (row.Parent is not Panel list) return;
        bool focused = row.IsKeyboardFocused;
        ForgetPageParts(row);
        var (rebuilt, select, retime) = Row(notice, now, RowSelected(notice));
        // Replacing a fixed-height row does not raise ScrollChanged or SizeChanged.
        rebuilt.OpacityMask = row.OpacityMask;
        int at = list.Children.IndexOf(row);
        list.Children.RemoveAt(at);
        list.Children.Insert(at, rebuilt);
        _pageRows[index] = (notice, notice.Revision, RowKey(notice, now), RowTime(notice, now), rebuilt, select, retime);
        if (focused) rebuilt.Focus();
    }

    // A row's relative time brought up to date where it stands.
    private void RetimeRow(int index, DateTimeOffset now)
    {
        var entry = _pageRows[index];
        string time = RowTime(entry.Notice, now);
        if (time == entry.Time) return;
        entry.Retime(now);
        _pageRows[index] = entry with { Time = time };
    }

    // The relative times the focus column shows, each brought up to date in place (RetimeFocus); filled as the column is built.
    private readonly List<Action<DateTimeOffset>> _focusTimes = [];
    private void RetimeFocus(DateTimeOffset now) { foreach (var retime in _focusTimes) retime(now); }

    // Builds the focus column again for a notice. keepPlace: the same notice stays in front, and its words keep where they were
    // scrolled to, all of them built at once so that the scroll bar does not grow as they arrive.
    private void SwapFocusColumn(Notice focus, NoticeCenter center, DateTimeOffset now, bool keepPlace)
    {
        var old = NoticesContent.Children[0];
        double offset = keepPlace && _focusScroll is { } kept && kept.IsDescendantOf(old) ? kept.VerticalOffset : 0;
        _focusKey = FocusKey(focus, now);
        _wordBatches?.Cancel(); _wordBatches = null;
        ForgetPageParts(old);
        NoticesContent.Children.RemoveAt(0);
        NoticesContent.Children.Insert(0, FocusColumn(focus, center, now, allWords: keepPlace));
        if (offset > 0 && _focusScroll is { } scroll) { scroll.UpdateLayout(); scroll.ScrollToVerticalOffset(offset); }
    }

    // A part of the page is taken away: the icons it waits for and the live times it shows are no longer followed.
    private void ForgetPageParts(UIElement old)
    {
        foreach (var reference in _waitingPlates.Keys.ToList())
        {
            var plates = _waitingPlates[reference];
            plates.RemoveAll(p => p.Plate.IsDescendantOf(old));
            if (plates.Count == 0) _waitingPlates.Remove(reference);
        }
        _liveRows.RemoveAll(row => row.Line.IsDescendantOf(old));
    }

    // The bell's 16 DIP box without a circle 1 DIP wider than the unseen dot, so the bell keeps clear of the dot on any fill.
    private static readonly Geometry NoticeBellCut = FrozenGeometry("M 0,0 H 16 V 16 H 0 Z M 11,2 A 3,3 0 1 0 17,2 A 3,3 0 1 0 11,2 Z");

    private (int Count, bool Enabled, string Language)? _noticeBadgeState;
    private void UpdateNoticeBadge(int? knownCount = null)
    {
        if (_app.Notices is null) return;
        int count = knownCount ?? UnreadCount(_app.Notices.Hub);
        var state = (count, Settings.NoticesEnabled, Loc.Language);
        if (_noticeBadgeState == state) return;
        _noticeBadgeState = state;
        bool unseen = count > 0 && Settings.NoticesEnabled;
        NoticesBadge.Visibility = unseen ? Visibility.Visible : Visibility.Collapsed;
        NoticesBell.Clip = unseen ? NoticeBellCut : null;
        AutomationProperties.SetName(NoticesPageButton, Loc.T("通知", "Notices") + (count > 0 ? " · " + NoticeText.Count(count) : ""));
        // The dot at the switch's edge follows the bell's while the notices page is beyond the window or in its faded slot.
        FitPageSwitch();
    }

    // ----- The notices page -----
    //
    // Two columns, as the music page: on the left the focus, one notice at a time with its application's icon as the cover, its
    // title, its words and what can be done with it; on the right today's notices, scrolling within the panel. The focus is an
    // incoming call, else the notice the user picked (in the list, or by resting the pointer on it on the island) while the list
    // shows it as the page comes into view (NoticePageFocus), else the newest.
    // Without any notice, one empty state takes both columns.

    // Status colors of the design: an incoming call (and a success), a warning, an error (danger), a coding agent at work; unread
    // dots. All from the theme, which keeps each readable on its surface (PanelThemes.Tokens).
    private static string CallColor => PanelTheme.Hex("success");
    private static string WaitColor => PanelTheme.Hex("caution");
    private static string WorkColor => PanelTheme.Hex("working");
    private static string UnreadColor => UI.Accent;
    // A call stays in front for this long after it arrived.
    private static readonly TimeSpan CallFocus = TimeSpan.FromMinutes(2);
    // The notice put in front (by a click in the list, or from the island); the list shows only unread ones, from each start on,
    // until "未读" is clicked off, so that a notice read leaves the list.
    private string? _noticeFocus;
    // "未读": "Agent" keeps its own, off as BrimDeck starts, so that its sessions all show; the other families share one, on as
    // BrimDeck starts. Each lasts in memory: closing the panel or choosing another family and coming back keeps it.
    private bool _noticeUnread = true, _agentsUnread;
    private bool NoticeUnread
    {
        get => _noticeFamily == NoticeFamily.Agents ? _agentsUnread : _noticeUnread;
        set { if (_noticeFamily == NoticeFamily.Agents) _agentsUnread = value; else _noticeUnread = value; }
    }

    // How many of the listed rows the list shows: a page as the page comes into view, a page more each time it is scrolled to its
    // end (ShowMoreNotices). The rows shown (built, or still to build) and the filter they were listed under.
    private int _noticeShown = NoticePageFocus.PageRows;
    private List<Notice> _pageListed = [];
    private bool _moreNoticeRows;
    private NoticeListFilter? _shownFilter;

    // The page comes into view: the list starts again from its first page. A page kept from the last time (KeepNoticesPage) still
    // serves while it shows no more than that; one scrolled further down is built again.
    private void ResetNoticePages()
    {
        _noticeShown = NoticePageFocus.PageRows;
        if (_pageListed.Count > NoticePageFocus.PageRows) _pageListed = [];
    }

    // The rows the list shows: as many as were asked for (_noticeShown), on through the row of the notice in front and the row the
    // keyboard is on, and through the row the list ended with when it was last built (_pageListed), so that a notice arriving at
    // the top does not take a row off its foot.
    private List<Notice> ShownRows(List<Notice> listed, Notice? focus, string? refocus)
    {
        int count = _noticeShown;
        if (focus is not null) { string conversation = Conversation(focus); count = Math.Max(count, listed.FindIndex(n => Conversation(n) == conversation) + 1); }
        if (refocus is not null) count = Math.Max(count, listed.FindIndex(n => n.Id == refocus) + 1);
        if (_pageListed.Count > 0) { string last = Conversation(_pageListed[^1]); count = Math.Max(count, listed.FindIndex(n => Conversation(n) == last) + 1); }
        return count >= listed.Count ? listed : listed.GetRange(0, count);
    }

    // The list scrolled to within a view's height of its end, or the keyboard on its last row: the next page's rows are added under
    // the rows there, in batches as the first page's are. Nothing while rows are still to build, or while the rows shown are no
    // longer the head of the list (a notice arrived or went: the page is brought up to date first, RenderNoticesPage).
    private void ShowMoreNotices()
    {
        if (!_moreNoticeRows || _pageScroll?.Content is not ViewportStack list || _noticeBatches is { Pending: true } || _turnsOf is not null || _app.Notices is not { } center) return;
        var listed = Listed(center);
        int start = _pageListed.Count;
        if (listed.Count <= start || !listed.Take(start).SequenceEqual(_pageListed, ReferenceEqualityComparer.Instance)) return;
        var more = listed.GetRange(start, Math.Min(NoticePageFocus.PageRows, listed.Count - start));
        _pageListed = [.. _pageListed, .. more];
        _moreNoticeRows = listed.Count > _pageListed.Count;
        _noticeShown = _pageListed.Count;
        var batches = new RowBatches<Notice>(more, (i, notice) => AddNoticeRow(list, start + i, notice, DateTimeOffset.UtcNow), PostNoticeRows, NoticeBatchSize, WatchPageLive);
        _noticeBatches = batches;
        batches.Start(0);
    }
    private string _focusKey = "";

    private Thickness PageMargin => new(_header.ContentSide, 0, Math.Max(0, _header.ContentSide - 6), 14);

    private static bool Today(Notice notice) => notice.ReceivedAt.ToLocalTime().Date == DateTime.Today;

    // Notices of one conversation: a chat application's with the same title (NoticeConversations). Any other notice stands alone.
    private static string Conversation(Notice notice) => NoticeConversations.Key(notice);

    // How many notices each listed conversation holds and whether any of them is unread, as of the last Listed.
    private readonly Dictionary<string, (int Count, bool Fresh)> _conversations = new(StringComparer.Ordinal);

    // The notices the right column lists: all kept ones or only the unread ones, of the family chosen, matching the search. A conversation takes one row, its newest listed notice; the
    // focus shows the others under it.
    private List<Notice> Listed(NoticeCenter center) => Listed(center, out _);
    private List<Notice> Listed(NoticeCenter center, out Dictionary<string, AgentSession> sessions)
    {
        var filter = NoticeFilter;
        var terms = filter.Terms;
        _searchTerms = terms;
        sessions = PageSessions();
        _conversations.Clear(); _sessionsUnread.Clear();
        var heads = new List<Notice>();
        foreach (var notice in center.Hub.Notices)
        {
            // A coding agent's notices are not listed while their session is: its row stands for them, unread while one of them is
            // (MainWindow.NoticeSessions.cs).
            if (SessionOfHook(notice, sessions) is { } session)
            {
                string sessionKey = SessionNoticeKey(session);
                var was = _sessionsUnread.GetValueOrDefault(sessionKey);
                _sessionsUnread[sessionKey] = (was.Listed || _freshNotices.Contains(notice.Id), was.Fresh || Fresh(notice));
                continue;
            }
            if (!NoticePageFocus.Listed(notice, filter, _freshNotices, terms)) continue;
            string key = Conversation(notice);
            bool fresh = Fresh(notice);
            if (_conversations.TryGetValue(key, out var seen)) { _conversations[key] = (seen.Count + 1, seen.Fresh || fresh); continue; }
            _conversations[key] = (1, fresh);
            heads.Add(notice);
        }
        return WithSessions(heads, filter, terms, sessions);
    }

    // A session's row: one row, unread while one of its notices is.
    private (int Count, bool Fresh) ConversationOf(Notice notice)
        => IsSession(notice) ? (1, _sessionsUnread.GetValueOrDefault(notice.Id).Fresh)
            : _conversations.TryGetValue(Conversation(notice), out var found) ? found : (1, Fresh(notice));

    // Each session's notices as of the last Listed: whether one of them was unread as the page came into view or arrived since
    // (the unread list keeps the session's row while so), and whether one of them is unread still (the row's dot).
    private readonly Dictionary<string, (bool Listed, bool Fresh)> _sessionsUnread = new(StringComparer.Ordinal);

    private Notice? FocusedNotice(NoticeCenter center)
    {
        var notices = center.Hub.Notices;
        var sessions = PageSessions();
        if (notices.Count == 0 && sessions.Count == 0) return null;
        var now = DateTimeOffset.UtcNow;
        // A notice of an agent's hook is shown as its session.
        Notice Shown(Notice notice) => SessionOfHook(notice, sessions) is { } session ? SessionNotice(session) : notice;
        if (notices.FirstOrDefault(n => n.Call && n.SourcePresent && now - n.ReceivedAt < CallFocus) is { } call) return call;
        if (_noticeFocus is not null)
        {
            if (sessions.TryGetValue(_noticeFocus, out var pickedSession)) return SessionNotice(pickedSession);
            if (notices.FirstOrDefault(n => n.Id == _noticeFocus) is { } picked) return Shown(picked);
        }
        // A sender that waits for an answer (an approval, a question) comes before the newest notice, the newest of them first.
        if (notices.FirstOrDefault(n => n.Awaited && center.Awaits(n)) is { } waiting) return Shown(waiting);
        // Then the newest: under "Agent" the most urgent session, else the newest notice or session.
        var newestSession = sessions.Values.Where(s => _noticeFamily != NoticeFamily.Agents || ShownRank(s)).OrderBy(s => _noticeFamily == NoticeFamily.Agents ? SessionRank(s) : 0).ThenByDescending(s => s.UpdatedAt).FirstOrDefault();
        var newest = notices.FirstOrDefault(n => SessionOfHook(n, sessions) is null);
        if (newestSession is not null && (newest is null || _noticeFamily == NoticeFamily.Agents || newestSession.UpdatedAt > newest.ReceivedAt)) return SessionNotice(newestSession);
        return newest ?? (notices.Count > 0 ? notices[0] : null);
    }

    // fresh: the page comes into view (the panel opens on it, or another page gives way to it).
    private void RenderNotices(bool fresh = false)
    {
        if (CurrentPage != DeckPage.Notices) return;
        _noticesPrebuilt = false; _noticesStale = false; _listAtFocus = false; _scrollToFocusPending = false;
        fresh |= NoticesContent.Visibility != Visibility.Visible;
        if (fresh) ResetSessionPlaces();
        // Coming into view on the open panel, the page moves in: the panel takes its size (PanelMotion.Reshape), or opens.
        if (fresh && _expanded && !_preview && Animates)
            _noticeRowsAt = Environment.TickCount64 + Math.Max(PanelMotion.Reshape, PanelMotion.Length(Settings.AnimationDuration, closing: false, keyboard: false));
        SubscribeNotices();
        RefreshStatus();
        ShowPageContent(DeckPage.Notices);
        ModelToolbar.Visibility = Visibility.Collapsed; ApplicationPages.Visibility = Visibility.Collapsed; ClockLabel.Visibility = Visibility.Visible;
        ApplyPageHeader(PanelHeader.ForPanel(ContentCanvas.Height));
        double offset = fresh ? 0 : _pageScroll?.VerticalOffset ?? 0;
        // Built again on screen, the list keeps its height while its rows arrive (ListColumn).
        double holdHeight = fresh ? 0 : (_pageScroll?.Content as FrameworkElement)?.ActualHeight ?? 0;
        // Worked from the keyboard, the page keeps the focus on the same notice when it is built again.
        string? refocus = NoticesContent.IsKeyboardFocusWithin ? _focusedNotice : null;
        NoticesContent.Children.Clear(); NoticesContent.ColumnDefinitions.Clear();
        ClearNoticeColumns();
        if (fresh) _pageListed = [];
        NoticesContent.Margin = PageMargin;
        var center = _app.Notices;
        var now = DateTimeOffset.UtcNow;
        SettleFamily(center);
        var focus = FocusedNotice(center);
        _pageKey = NoticePageKey(center, focus); _noticeLayout = NoticeLayout();
        _rowsFocus = focus;
        MarkReadOnPage(center, focus);
        KeepNoticeForm(focus);
        _focusKey = FocusKey(focus, now);
        RenderNoticeToolbar();
        if (focus is null) { NoticesContent.Children.Add(_pageEmpty = Empty(center)); WatchPageLive(); return; }
        // The columns share the width by proportion (the list's share can be dragged: MainWindow.NoticeColumns.cs), but the list
        // never gets less than ListMinimum: at the narrowest page (440) the proportion alone left it about 170 DIP, too little for
        // a title, a time and a header.
        AddNoticeColumns();
        var left = FocusColumn(focus, center, now);
        // The planner's editor on a focus column too narrow for it takes the list's place as well (MainWindow.NoticeForm.cs); the
        // list stays built, hidden, so its rows and scroll are there again when the editor closes.
        bool covered = NoticeFormOpen(focus) && FocusColumnWidth() < EditorColumn;
        if (covered) { Grid.SetColumnSpan(left, 2); Panel.SetZIndex(left, 5); }
        NoticesContent.Children.Add(left);
        var right = ListColumn(center, focus, now, refocus, offset > 0, holdHeight);
        Grid.SetColumn(right, 1);
        if (covered) right.Visibility = Visibility.Hidden;
        NoticesContent.Children.Add(right);
        if (offset > 0 && _pageScroll is { } scroll) { scroll.UpdateLayout(); scroll.ScrollToVerticalOffset(offset); }
        if (refocus is not null && _pageRows.FirstOrDefault(r => r.Notice.Id == refocus).Row is { } focused)
            Dispatcher.BeginInvoke(() => focused.Focus(), System.Windows.Threading.DispatcherPriority.Input);
        WatchPageLive();
        // Coming into view on the open panel, the list shows the selected row; built while the panel is closed, it does so as the
        // panel opens (ShowNoticesOnOpening).
        if (fresh && (_expanded || _preview))
        {
            string? conversation = _rowsFocus is { } shown ? Conversation(shown) : null;
            if (_pageRows.Any(r => Conversation(r.Notice) == conversation)) ScrollListToFocus();
            else _scrollToFocusPending = conversation is not null;
        }
    }

    // The notice in the focus has been read, with the rest of its conversation, which the focus shows under it: their dots go.
    // On screen (onScreen: about to be, NoticesPageShown) they are read for good, which takes them off the collapsed count and the
    // page switch's dot; a page built while the panel is closed only draws them so.
    private void MarkReadOnPage(NoticeCenter center, Notice? focus, bool onScreen = false)
    {
        if (focus is null || _freshNotices.Count == 0 && center.Hub.UnviewedCount == 0) return;
        // Marked unread from its menu while in the focus: it stays so until picked again or another notice takes the focus.
        if (_keptUnread is { } kept) { if (Conversation(focus) == kept) return; _keptUnread = null; }
        onScreen |= _expanded && !_preview && CurrentPage == DeckPage.Notices;
        string conversation = Conversation(focus);
        // A session in front: its agent's notices, every turn's, and no other session's.
        var sessions = IsSession(focus) ? PageSessions() : null;
        bool Member(Notice notice) => sessions is null ? Conversation(notice) == conversation
            : SessionOfHook(notice, sessions) is { } session && SessionNoticeKey(session) == focus.Id;
        List<string>? read = null;
        foreach (var notice in center.Hub.Notices)
        {
            if (!Member(notice)) continue;
            if (_freshNotices.Contains(notice.Id)) _readOnPage[notice.Id] = notice.ReceivedAt;
            if (onScreen && !notice.Viewed) (read ??= []).Add(notice.Id);
        }
        if (read is not null) center.Hub.MarkViewed(read);
    }

    // The unread list from now on leaves out what was read on the page; a new set, so that the page key changes.
    private void ShowUnreadOnly()
    {
        if (_readOnPage.Count > 0)
        {
            var read = _app.Notices.Hub.Notices.Where(ReadOnPage).Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
            _freshNotices = _freshNotices.Where(id => !read.Contains(id)).ToHashSet();
            _readOnPage.Clear();
        }
        NoticeUnread = true;
        RenderNotices();
    }

    private ScrollViewer? _pageScroll;
    // The height of the fade at the foot of the list, and of the one under a long text in the focus.
    private const double FadeHeight = 36, WordsFadeHeight = 18, NoticeListGap = 10;
    // The least width of the focus and of the list (DIP).
    private const double FocusMinimum = 170, ListMinimum = 228;

    // What the focus column shows apart from what RowKey covers: its live words. Its relative times are not in it: they are brought
    // up to date in place (RetimeFocus); in the key, the column was built again, all its messages at once, each time one moved on.
    private string FocusKey(Notice? notice, DateTimeOffset now) => notice is null ? "" : string.Join('\u0001', notice.Id, notice.Revision,
        notice.Progress, NoticeClock.IsLive(notice.Timing, now), _app.Notices.CanOpen(notice), AgendaKey(notice),
        IsSession(notice) && SessionOf(notice) is { } session ? SessionMeta(session, now) : "");

    // ----- The focus column -----

    // allWords: the other messages of the conversation are built at once rather than in passes (SwapFocusColumn). asSession: the
    // notice is the approval or the question of a session, shown under the session's state and name (SessionColumn).
    private FrameworkElement FocusColumn(Notice notice, NoticeCenter center, DateTimeOffset now, bool allWords = false, BrimDeck.Core.Agents.AgentSession? asSession = null)
    {
        if (asSession is null) _focusTimes.Clear();
        if (asSession is null && IsSession(notice) && SessionOf(notice) is { } session) return SessionColumn(notice, session, center, now, allWords);
        _focusScroll = null;
        // The editor adding the notice to the planner, or changing what it added, takes the column's place.
        if (asSession is null && NoticeFormColumn(notice, out _) is { } editor) return editor;
        var accent = PanelTheme.Readable(center.Icons.AccentFor(notice, Settings.NoticeRule(notice.AppKey)));
        _focusWords.Clear();
        var column = new Grid { Margin = new Thickness(0, 4, 20, 0), ClipToBounds = false };
        // A faint glow in the color of the picture in front (the sender's avatar, or the application's icon) behind the column, as
        // the music page takes its color from the cover. As wide as the column (and 60 beyond it to the left), not a fixed 420: a glow
        // wider than its column is cut at the column's edge where it is still visible.
        var glow = new Border
        {
            Height = 300, Margin = new Thickness(-60, -64, 0, 0), HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false
        };
        PaintGlow(glow, notice);
        _focusGlow = (glow, notice);
        column.Children.Add(glow);
        var stack = new DockPanel { LastChildFill = true };
        column.Children.Add(stack);

        // The status line: what kind of notice is in front, and how many of the same conversation it stands for.
        string conversation = Conversation(notice);
        var group = center.Hub.Notices.Where(n => Conversation(n) == conversation).ToList();
        var meta = new DockPanel { Height = 20 };
        DockPanel.SetDock(meta, System.Windows.Controls.Dock.Top); stack.Children.Add(meta);
        var (status, color) = asSession is not null ? SessionWord(asSession) : StatusOf(notice, center);
        // A dot and the words centred together by the letters as drawn (DotWords).
        if (color is not null) meta.Children.Add(DotWords(status, 12, 20, color, color, 6, FontWeights.SemiBold));
        else meta.Children.Add(UI.Fixed(status, 12, 20, UI.Secondary, FontWeights.SemiBold));
        // A notice closed at its source says so here, ahead of what else the line says: the hero has no line for it.
        string merged = group.Count > 1 ? Loc.T($"{group.Count} 条合并", $"{group.Count} merged") : "";
        string aside = asSession is not null ? SessionMeta(asSession, now)
            : !ShownPresent(notice) ? Loc.T("来源已关闭", "Closed at the source") + (merged.Length > 0 ? " · " + merged : "")
            : merged.Length > 0 ? merged : NoticeText.OriginName(notice.Origin, notice.Distro);
        var asideText = UI.Fixed(aside, 11.5, 20, UI.Tertiary); asideText.HorizontalAlignment = HorizontalAlignment.Right;
        meta.Children.Add(asideText);

        // The hero: the icon as the cover, the application and when, the title, and where it came from.
        var hero = new Grid { Margin = new Thickness(0, 12, 0, 0) };
        hero.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        hero.ColumnDefinitions.Add(new ColumnDefinition());
        DockPanel.SetDock(hero, System.Windows.Controls.Dock.Top); stack.Children.Add(hero);
        // The cover is drawn at 56 and shown smaller on a narrow column (HeroNarrow), leaving the words more room.
        var plate = NoticePlate(notice, 56);
        var cover = new Viewbox { Width = 56, Height = 56, Stretch = Stretch.Uniform, Child = plate };
        var coverBox = new Border { Child = cover, VerticalAlignment = VerticalAlignment.Center };
        hero.Children.Add(coverBox);
        // Only the icon opens what the main button opens: the application, or else the mailbox ("打开邮箱"). The words beside it are
        // for selecting and copying, and a press between them does nothing. The hero takes a right click anywhere (OfferCopy).
        hero.Background = Brushes.Transparent;
        Func<Task>? openFromIcon = center.CanOpen(notice) ? () => OpenFromPage(notice)
            : !AgendaReminders.Owns(notice) && PageMainAction(notice, center) is { Kind: NoticeActionKind.Open } mailbox ? async () => { await center.RunAsync(notice, mailbox); RenderNotices(); } : null;
        if (openFromIcon is not null)
        {
            coverBox.Background = Brushes.Transparent; coverBox.Cursor = Cursors.Hand;
            coverBox.MouseLeftButtonUp += (_, e) => { e.Handled = true; _ = openFromIcon(); };
        }
        var who = new StackPanel { Margin = new Thickness(14, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(who, 1); hero.Children.Add(who);
        // The sender's second line (a project, a branch, a session) stands between the source and the time.
        // A session's approval or question names the session; what it asks ("请求运行命令") is the third line. Any other notice has
        // two lines, as a session's focus has (SessionHero): its kind ("消息") on a third said nothing the status line does not.
        string SourceWords(DateTimeOffset at) => notice.AppName + (notice.Context.Length > 0 ? " · " + notice.Context : "") + " · " + NoticeText.Relative(notice.ReceivedAt, at);
        var source = SelectableWords(asSession is not null ? asSession.Name + (asSession.Project.Length > 0 ? " · " + asSession.Project : "") : SourceWords(now), 12, 17, UI.Secondary, line: true);
        who.Children.Add(TrimmedLine(source));
        // A selection in the line is kept while its time has not moved on: setting its text clears it.
        if (asSession is null) _focusTimes.Add(at => { if (SourceWords(at) is var words && source.Text != words) source.Text = words; });
        // A verification code is hidden wherever the notice shows its words, and a screen reader is told so instead of hearing dots.
        var shown = NoticeCodes.Words(notice, Settings.CodesHidden);
        var title = SelectableWords(asSession?.Shown ?? (shown.Title.Length > 0 ? shown.Title : notice.AppName), 19, 25, UI.Primary, line: true, FontWeights.SemiBold);
        title.Margin = new Thickness(0, 2, 0, 0);
        if (asSession is null && shown.HasCode && notice.Title.Length > 0) AutomationProperties.SetName(title, shown.SpokenTitle);
        who.Children.Add(TrimmedLine(title));
        string context = asSession is not null ? shown.Title : "";
        Grid? contextLine = null;
        if (context.Length > 0) { var ctx = SelectableWords(context, 12, 17, UI.Tertiary, line: true); ctx.Margin = new Thickness(0, 2, 0, 0); contextLine = TrimmedLine(ctx); who.Children.Add(contextLine); }
        // On a narrow column the cover is smaller, and the third line is left out where it does not fit whole: cut, it says too
        // little to keep. The title and the line above it end in "…" (TrimmedLine).
        hero.SizeChanged += (_, e) =>
        {
            if (!e.WidthChanged) return;
            bool narrow = e.NewSize.Width < HeroNarrow;
            cover.Width = cover.Height = narrow ? 40 : 56;
            who.Margin = new Thickness(narrow ? 10 : 14, 0, 0, 0);
        };
        // The line's whole width is kept (FitLineBox): measuring it again at each new width of a drag cost a layout of its words per frame.
        if (contextLine is not null && contextLine.Children[1] is FitLineBox whole)
            who.SizeChanged += (_, e) =>
            {
                if (e.WidthChanged) contextLine.Visibility = whole.Natural <= e.NewSize.Width ? Visibility.Visible : Visibility.Collapsed;
            };

        // The buttons, at the foot of the column.
        TextBox? mailBody = null;
        string? MailText() => mailBody?.Text;
        var buttons = FocusButtons(notice, center, asSession, MailText);
        DockPanel.SetDock(buttons, System.Windows.Controls.Dock.Bottom); stack.Children.Add(buttons);
        // A sender's questions take the place of the strip and the words: the questions are the words.
        if (QuestionFormFor(notice, center) is { } questions) { stack.Children.Add(questions); return column; }
        // Above them, what BrimDeck read from the notice: a time to add to the planner, what was added, a verification code.
        // A WeChat chat can be answered here, right above the buttons.
        // A session's approval offers neither (its session's focus shows what it asks and the answers only).
        if (asSession is null && NoticeReplyStrip(notice, center) is { } reply) { DockPanel.SetDock(reply, System.Windows.Controls.Dock.Bottom); stack.Children.Add(reply); }
        if (asSession is null && NoticeAgendaStrip(notice) is { } strip) { DockPanel.SetDock(strip, System.Windows.Controls.Dock.Bottom); stack.Children.Add(strip); }

        // The words, scrolling within the column when they are long; the other messages of the same conversation under them. Only
        // the messages in view are laid out again for each width of a drag (ViewportStack).
        var words = new ViewportStack { Margin = new Thickness(0, 0, 0, WordsFadeHeight) };
        if (NoticeTimeLine(notice, now) is { } timeLine) { timeLine.FontSize = 13; timeLine.FontWeight = FontWeights.SemiBold; timeLine.Margin = new Thickness(0, 0, 0, 4); words.Children.Add(timeLine); }
        if (notice.Body.Length > 0)
        {
            var body = SelectableWords(shown.Body, group.Count > 1 ? 14 : 13, group.Count > 1 ? 22 : 21, UI.Primary, line: false);
            if (shown.HasCode) AutomationProperties.SetName(body, shown.SpokenBody);
            if (group.Count > 1)
            {
                // Among the messages of a conversation the newest carries its time on the right as the others do.
                var newest = new DockPanel();
                var when = UI.Fixed(NoticeText.Relative(notice.ReceivedAt, now), 11, 22, UI.Tertiary);
                DockPanel.SetDock(when, System.Windows.Controls.Dock.Right); when.Margin = new Thickness(8, 0, 0, 0); when.VerticalAlignment = VerticalAlignment.Top;
                newest.Children.Add(when);
                _focusTimes.Add(at => SetTime(when, notice, at));
                newest.Children.Add(body);
                words.Children.Add(newest);
            }
            else
            {
                words.Children.Add(body);
                if (!_preview && _app.Mail?.BodyReader(notice) is { } read)
                {
                    mailBody = body;
                    BindMailBody(column, words, body, notice, read, Settings.CodesHidden);
                }
            }
        }
        if (notice.Code.Length > 0) words.Children.Add(NoticeCodeBlock(notice.Code));
        if (notice.Progress is { } progress) words.Children.Add(ProgressTrack(progress, accent));
        if (group.Count > 1)
        {
            // The other messages in full, wrapped and selectable like the newest: a chat's messages are put together here, so cutting
            // them to a line would leave the rest of what was said nowhere to read. Up to twenty, the first few at once and the rest
            // from queued passes: built all at once, their text boxes held the panel's opening for well over a frame.
            words.Children.Add(new Border { Height = 1, Background = UI.Brush(UI.Hairline), Margin = new Thickness(0, 8, 0, 2) });
            var others = group.Where(n => !ReferenceEquals(n, notice)).Take(20).ToList();
            _wordBatches = new RowBatches<Notice>(others, (_, other) => AddOtherWords(words, other, now),
                PostNoticeRows, OtherWordsBatch);
            _wordBatches.Start(allWords ? others.Count : InitialOtherWords);
        }
        var scroll = new ScrollViewer { Content = words, Margin = new Thickness(0, 14, 0, 0), VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false, PanningMode = PanningMode.VerticalOnly,
            Background = Brushes.Transparent };
        _focusScroll = PassWheel(scroll);
        // A right click on the words or on the lines beside the icon offers to copy what is selected, the whole text and the title.
        // Also after a text box has marked the click handled, and marking it handled here keeps the text box's own menu away.
        void OfferCopy(object sender, MouseButtonEventArgs e)
        {
            string selected = WordsBox(e.OriginalSource) is { SelectionLength: > 0 } picked ? picked.SelectedText : "";
            var text = MailText() ?? CopyText(notice, group.Count > 0 ? group : [notice]);
            if (selected.Length == 0 && text is not { Length: > 0 }) return;
            e.Handled = true;
            var menu = NewMenu();
            if (selected.Length > 0) menu.Items.Add(Item(Loc.T("复制所选文字", "Copy selection"), () => CopyWords(selected)));
            if (text is { Length: > 0 }) menu.Items.Add(Item(Loc.T("复制内容", "Copy text"), () => CopyWords(text)));
            if (shown.Title.Length > 0) menu.Items.Add(Item(Loc.T("复制标题", "Copy title"), () => CopyWords(shown.Title)));
            OpenMenu(menu, (FrameworkElement)sender, atPointer: true);
        }
        scroll.AddHandler(MouseRightButtonUpEvent, new MouseButtonEventHandler(OfferCopy), true);
        hero.AddHandler(MouseRightButtonUpEvent, new MouseButtonEventHandler(OfferCopy), true);
        // A long text fades at the column's foot rather than being cut mid line.
        NoticeFade.Foot(scroll, WordsFadeHeight);
        stack.Children.Add(scroll);
        return column;
    }

    // The earlier messages of the focus's conversation built at once, and per queued pass afterwards.
    private const int InitialOtherWords = 4, OtherWordsBatch = 3;
    // The focus column's words, while it shows them.
    private ScrollViewer? _focusScroll;
    private RowBatches<Notice>? _wordBatches;

    private static void BindMailBody(FrameworkElement column, Panel words, TextBox body, Notice notice, Func<CancellationToken, Task<string?>> read, bool hideCodes)
    {
        var status = UI.Text("", 12, UI.Secondary);
        words.Children.Add(status);
        CancellationTokenSource? pending = null;
        bool complete = false;
        async void ReadWhenVisible(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (!column.IsVisible)
            {
                pending?.Cancel();
                pending = null;
                return;
            }
            if (complete || pending is not null) return;
            using var request = new CancellationTokenSource();
            pending = request;
            status.Text = Loc.T("正在读取邮件全文…", "Loading full message…");
            try
            {
                string? text = await read(request.Token);
                if (request.IsCancellationRequested) return;
                if (text is null)
                {
                    status.Text = Loc.T("收件箱中找不到这封邮件。", "Message no longer in the inbox.");
                    return;
                }
                if (string.IsNullOrWhiteSpace(text))
                {
                    status.Text = Loc.T("这封邮件没有可显示的文字正文。", "This message has no text body to display.");
                    complete = true;
                    return;
                }
                string subject = notice.Body.Split('\n', 2)[0];
                string full = subject + "\n" + text;
                var masked = hideCodes ? NoticeCodes.Words(notice.Title, full) : null;
                body.Text = masked?.Body ?? full;
                body.FlowDirection = NoticeText.RightToLeft(body.Text) ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
                AutomationProperties.SetName(body, masked?.HasCode == true ? masked.SpokenBody : "");
                status.Visibility = Visibility.Collapsed;
                complete = true;
            }
            catch (Exception) when (request.IsCancellationRequested) { }
            catch (Exception)
            {
                status.Text = Loc.T("无法读取全文。请检查邮箱连接后重新打开邮件。", "Could not load the full message. Check the mailbox connection and reopen the message.");
            }
            finally { if (ReferenceEquals(pending, request)) pending = null; }
        }
        column.IsVisibleChanged += ReadWhenVisible;
    }

    // One earlier message of the focus's conversation under its newest: its words, wrapped, and when it came on the right.
    private void AddOtherWords(Panel words, Notice other, DateTimeOffset now)
    {
        var otherWords = NoticeCodes.Words(other, Settings.CodesHidden);
        if (otherWords.Body.Length == 0) return;
        var line = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
        var when = UI.Fixed(NoticeText.Relative(other.ReceivedAt, now), 11, 20, UI.Tertiary);
        DockPanel.SetDock(when, System.Windows.Controls.Dock.Right); when.Margin = new Thickness(8, 0, 0, 0); when.VerticalAlignment = VerticalAlignment.Top;
        line.Children.Add(when);
        _focusTimes.Add(at => SetTime(when, other, at));
        var text = SelectableWords(otherWords.Body, 13, 20, UI.Secondary, line: false);
        if (otherWords.HasCode) AutomationProperties.SetName(text, otherWords.SpokenBody);
        line.Children.Add(text);
        words.Children.Add(line);
    }

    // Words of the focus that the pointer can select (PanelSelectableText), drawn as the text they replace. line: one line of the
    // given height, cut at the column's edge (TrimmedLine gives it an ellipsis; a drag along it brings the rest into view); otherwise
    // wrapped. A press on them gives the panel the keyboard, so Ctrl+C copies the selection.
    private TextBox SelectableWords(string text, double size, double lineHeight, string color, bool line, FontWeight? weight = null)
    {
        var box = new TextBox
        {
            Style = (Style)FindResource("PanelSelectableText"), Text = text, FontFamily = UI.PanelFont, FontSize = size, FontWeight = weight ?? FontWeights.Normal,
            Foreground = UI.Brush(color), TextWrapping = line ? TextWrapping.NoWrap : TextWrapping.Wrap,
            FlowDirection = NoticeText.RightToLeft(text) ? FlowDirection.RightToLeft : FlowDirection.LeftToRight
        };
        TextBlock.SetLineHeight(box, lineHeight); TextBlock.SetLineStackingStrategy(box, LineStackingStrategy.BlockLineHeight);
        if (line) { box.Height = lineHeight; box.VerticalContentAlignment = VerticalAlignment.Center; }
        box.PreviewMouseLeftButtonDown += (_, _) => TakeKeyboardForWords();
        WatchWords(box);
        return box;
    }

    // Selectable words of the focus column. Each text box keeps its selection, and shows it after losing the keyboard
    // (PanelSelectableText), so a left press anywhere on the panel other than in a box clears the selections of every other box,
    // as a press beside selected text does in a browser.
    private void WatchWords(TextBox box)
    {
        _focusWords.Add(box);
        if (_wordsPressWatched) return;
        _wordsPressWatched = true;
        PreviewMouseLeftButtonDown += (_, e) =>
        {
            var pressed = WordsBox(e.OriginalSource);
            foreach (var other in _focusWords) if (!ReferenceEquals(other, pressed) && other.SelectionLength > 0) other.Select(0, 0);
        };
    }
    private bool _wordsPressWatched;

    // Below this width (DIP) the hero shows its cover at 40 instead of 56.
    private const double HeroNarrow = 260;

    // A line of SelectableWords that ends in "…" where the column cuts it. A text box has no ellipsis, so while its words are cut
    // and nothing in them is selected or pressed, the same words in a TextBlock that trims them are shown in its place. The box
    // stays under the pointer (it is only made transparent), so a press shows it again, and a drag selects and brings the rest into view.
    private static Grid TrimmedLine(TextBox box)
    {
        var shown = new BrowserLabel
        {
            Text = box.Text, FontFamily = box.FontFamily, FontSize = box.FontSize, FontWeight = box.FontWeight, Foreground = box.Foreground, FlowDirection = box.FlowDirection,
            TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis, IsHitTestVisible = false, VerticalAlignment = VerticalAlignment.Top,
            LineHeight = TextBlock.GetLineHeight(box), LineStackingStrategy = LineStackingStrategy.BlockLineHeight, Opacity = 0
        };
        // The trimmed words are laid out again only while they are cut (FitLineBox), not at every width of a drag.
        var fit = new FitLineBox { Child = shown, IsHitTestVisible = false };
        var host = new Grid { Margin = box.Margin, Children = { box, fit } };
        box.Margin = new Thickness(0);
        bool pressed = false, placed = false;
        void Update()
        {
            // The trimmed words start where the box's first letter does, which a text box sets in from its edge by itself. Left to
            // right that place does not change with the width, so it is asked for once.
            if ((!placed || box.FlowDirection == FlowDirection.RightToLeft) && box.IsLoaded && box.Text.Length > 0
                && box.GetRectFromCharacterIndex(0) is { IsEmpty: false } first && double.IsFinite(first.Left) && double.IsFinite(first.Top))
            {
                var margin = new Thickness(first.Left, first.Top, first.Left, -first.Top);
                if (shown.Margin != margin) shown.Margin = margin;
                placed = true;
            }
            bool trimmed = !pressed && box.SelectionLength == 0 && !box.IsKeyboardFocusWithin && fit.Cut;
            if (trimmed && shown.Opacity == 0) box.ScrollToHome();
            shown.Opacity = trimmed ? 1 : 0;
            box.Opacity = trimmed ? 0 : 1;
        }
        host.SizeChanged += (_, _) => host.Dispatcher.BeginInvoke(Update, System.Windows.Threading.DispatcherPriority.Loaded);
        box.PreviewMouseLeftButtonDown += (_, _) => { pressed = true; Update(); };
        box.PreviewMouseLeftButtonUp += (_, _) => { pressed = false; Update(); };
        box.LostMouseCapture += (_, _) => { pressed = false; Update(); };
        box.SelectionChanged += (_, _) => { if (!pressed) Update(); };
        box.LostKeyboardFocus += (_, _) => Update();
        // New words (a relative time moved on, RetimeFocus): the trimmed copy takes them, and the line's whole width is measured again.
        box.TextChanged += (_, _) =>
        {
            shown.Text = box.Text; fit.Reset(); placed = false;
            host.Dispatcher.BeginInvoke(Update, System.Windows.Threading.DispatcherPriority.Loaded);
        };
        return host;
    }

    // The focus column's selectable words (SelectableWords), from the column built last.
    private readonly List<TextBox> _focusWords = [];

    // The panel opens without the keyboard (PanelKeyboard). A press on the words takes it, before the text box handles the press,
    // so the selection can be copied with Ctrl+C; the window that had it gets it back when the panel closes. Under mouse
    // pass-through without the keyboard (PanelTakesKeyboard) the panel keeps out of it, and the right-click menu still copies.
    private void TakeKeyboardForWords()
    {
        if (IsActive || !PanelTakesKeyboard) return;
        if (PanelKeys.Take()) _app.Shelf.TypingTarget = PanelKeys.Previous;
    }

    // The text box of the focus's words that holds an element the pointer is on, or null.
    private static TextBox? WordsBox(object? source)
    {
        for (var element = source as DependencyObject; element is not null; element = element is Visual ? VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element))
            if (element is TextBox box) return box;
        return null;
    }

    // Whether the page shows a notice as still there at its source: a test notice, and one whose source never says it is gone
    // (NoticeKeys.NeverClosed: a taskbar flash, a Feishu banner, a DingTalk message popup), are never "closed at the source".
    private static bool ShownPresent(Notice notice) => notice.SourcePresent || notice.Origin == NoticeOrigin.Test || NoticeKeys.NeverClosed(notice.InstanceKey);

    // The status line's words and its dot's color (null for no dot).
    private static (string Text, string? Color) StatusOf(Notice notice, NoticeCenter center)
    {
        if (notice.Call) return (Loc.T("来电", "Incoming call"), CallColor);
        if (WaitingStatus(notice) is { } waiting) return waiting;
        if (notice.Category == NoticeCategory.Error) return (NoticeText.CategoryName(notice.Category), PanelTheme.Hex("danger"));
        if (notice.Category == NoticeCategory.Warning) return (NoticeText.CategoryName(notice.Category), WaitColor);
        bool latest = center.Hub.Notices.Count > 0 && ReferenceEquals(center.Hub.Notices[0], notice);
        return (latest ? Loc.T("最新", "Latest") : Loc.T("通知", "Notice"), null);
    }

    private static FrameworkElement ProgressTrack(double progress, Color accent)
    {
        double done = Math.Clamp(progress, 0, 1);
        var row = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
        var label = UI.Fixed(Loc.T($"{done:P0}", $"{done:P0}"), 11, 16, UI.Tertiary); DockPanel.SetDock(label, System.Windows.Controls.Dock.Right); label.Margin = new Thickness(10, 0, 0, 0);
        row.Children.Add(label);
        var track = new Grid { Height = 3, VerticalAlignment = VerticalAlignment.Center };
        track.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(done, GridUnitType.Star), MinWidth = 3 });
        track.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1 - done, GridUnitType.Star) });
        var rail = new Border { Background = UI.Brush(UI.Track), CornerRadius = new CornerRadius(1.5) }; Grid.SetColumnSpan(rail, 2);
        track.Children.Add(rail);
        track.Children.Add(new Border { Background = new SolidColorBrush(accent), CornerRadius = new CornerRadius(1.5) });
        row.Children.Add(track);
        AutomationProperties.SetName(row, Loc.T($"进度 {done:P0}", $"Progress {done:P0}"));
        return row;
    }

    // Delete, the notice's own and BrimDeck's actions, and opening the application as the main one on the right. asSession: the
    // notice is a coding agent's approval or question, shown as its session (SessionColumn): the buttons are those of every
    // session's focus, delete (first, as every notice's) and its turns, then the answers; nothing is copied or added to the planner
    // from it.
    private FrameworkElement FocusButtons(Notice notice, NoticeCenter center, BrimDeck.Core.Agents.AgentSession? asSession, Func<string?> mailText)
    {
        // Delete and the notice's own actions, then the main button, which stays at the right. Where they do not fit one line, "打开应用"
        // becomes a round icon like the others, then copy is left out and the buttons move closer; they wrap to a second line only
        // where even that does not fit (NoticeButtons).
        var row = new NoticeButtons { Margin = new Thickness(0, 12, 0, 0) };
        var flow = row.Children;
        if (asSession is not null)
        {
            flow.Add(SessionDeleteButton(asSession, center));
            flow.Add(TurnsButton(asSession));
        }
        else
        {
            // Delete takes the whole conversation the focus shows: left behind, its earlier messages would take the row again.
            string conversation = Conversation(notice);
            var members = center.Hub.Notices.Where(n => Conversation(n) == conversation).ToList();
            string deleteName = members.Count > 1 ? Loc.T($"删除这个会话的 {members.Count} 条记录", $"Delete this conversation's {members.Count} notices") : Loc.T("删除这条记录", "Delete this notice");
            var delete = PillButton("", deleteName, () => { foreach (var member in members) center.Delete(member); _noticeFocus = null; RenderNotices(); });
            ((Border)delete.Content).Child = new BrowserLabel { Text = "", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 13, Foreground = UI.Brush(UI.Primary), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            ((Border)delete.Content).Padding = new Thickness(0); delete.Width = 32; delete.ToolTip = deleteName;
            flow.Add(delete);
            if (CopyText(notice, members) is { Length: > 0 } text)
            {
                string copyName = Loc.T("复制内容", "Copy text");
                Button? copyAll = null;
                copyAll = GlyphPill("", copyName, () => SayCopied(copyAll!, CopyWords(mailText() ?? text), copyName));
                flow.Add(copyAll);
                row.Optional = copyAll;
            }
            foreach (var add in NoticeAddButtons(notice)) flow.Add(add);
        }
        // The notice's own buttons that can still do something (NoticeCenter.Buttons): one that answers its sender while the sender
        // waits, one that copies or opens always. When no application can be opened, the page's main one is the sender's main button,
        // else its first that opens something ("打开邮箱" of a mail), which then turns into the open icon as "打开应用" does.
        var own = center.Buttons(notice).Take(NoticeIntake.ButtonLimit(notice.ReplaceKey)).ToList();
        var mainAction = PageMainAction(notice, center);
        // A coding agent's approval keeps its main answer and the first other one ("允许", "拒绝") in the row; what else the tool
        // offers ("总是允许 …（本项目）", "允许访问 …（本会话）", "在 Codex 中处理") is listed by "更多" beside the main one, as the tools
        // list it under the arrow of their own "允许". In the row they took a line each, and pushed the main one below the column's
        // foot and the command out of sight.
        var choices = BrimDeck.Core.Agents.AgentKeys.Ask(notice.ReplaceKey) is not null && !AgendaReminders.Owns(notice)
            ? own.Where(action => !ReferenceEquals(action, mainAction)).Skip(1).ToList() : [];
        foreach (var action in own.Where(action => !choices.Contains(action)).OrderBy(action => ReferenceEquals(action, mainAction)))
        {
            bool main = ReferenceEquals(action, mainAction);
            if (main && choices.Count > 0) flow.Add(MoreChoices(notice, center, choices));
            if (AgendaReminders.Owns(notice)) { flow.Add(ReminderButton(notice, action, main)); if (main) row.MainLast = true; continue; }
            var button = PillButton(action.Label, action.Label, async () => { await center.RunAsync(notice, action); RenderNotices(); }, primary: main);
            flow.Add(button);
            if (!main) continue;
            row.MainLast = true;
            if (action.Kind == NoticeActionKind.Open) CompactToOpenIcon(row, button, action.Label);
        }
        foreach (var action in center.TimeActions(notice).Take(2))
            flow.Add(PillButton(action.Label, action.Label, () => { center.TimeAction(notice, action.Key); RenderNotices(); }));
        // A call that still rings is answered or declined here, with its window's own buttons, in place of opening the application.
        if (center.CanAnswer(notice))
        {
            flow.Add(AnswerButton(notice, center, CallAnswer.Decline));
            if (center.CanAnswerWithVoice(notice)) flow.Add(AnswerButton(notice, center, CallAnswer.Voice));
            flow.Add(AnswerButton(notice, center, CallAnswer.Accept));
            row.MainLast = true;
        }
        else if (center.CanOpen(notice))
        {
            string open = Loc.T("打开应用", "Open app");
            var main = PillButton(open, open, () => _ = OpenFromPage(notice), primary: true);
            row.MainLast = true;
            CompactToOpenIcon(row, main, open);
            flow.Add(main);
        }
        // The row sets the space between its buttons itself (NoticeButtons.Gap).
        foreach (var button in flow.OfType<FrameworkElement>()) button.Margin = new Thickness(0);
        return row;
    }

    // "更多 ▾": the further answers of an agent's approval, in a menu under it.
    private Button MoreChoices(Notice notice, NoticeCenter center, List<NoticeAction> choices)
    {
        string name = Loc.T("更多 ▾", "More ▾");
        Button? more = null;
        more = PillButton(name, Loc.T("更多允许方式", "More ways to answer"), () =>
        {
            var menu = NewMenu();
            foreach (var action in choices) menu.Items.Add(Item(action.Label, async () => { await center.RunAsync(notice, action); RenderNotices(); }));
            OpenMenu(menu, more!);
        });
        return more;
    }

    // The sender's button that the page shows as its main one, when no application can be opened: its main button, else its first
    // that opens something.
    private static NoticeAction? PageMainAction(Notice notice, NoticeCenter center)
    {
        if (center.CanOpen(notice)) return null;
        var own = center.Buttons(notice).Take(NoticeIntake.ButtonLimit(notice.ReplaceKey)).ToList();
        return own.FirstOrDefault(action => action.Primary) ?? own.FirstOrDefault(action => action.Kind == NoticeActionKind.Open);
    }

    // Lets the row turn its main button, one that opens something, into a round open icon where its words do not fit.
    private static void CompactToOpenIcon(NoticeButtons row, Button main, string name)
    {
        var face = (Border)main.Content;
        var words = face.Child;
        var icon = AgendaDraw.Icon(OpenIcon, 14, PanelTheme.Hex("surface"));
        icon.HorizontalAlignment = HorizontalAlignment.Center; icon.VerticalAlignment = VerticalAlignment.Center;
        row.CompactMain = compact =>
        {
            face.Child = compact ? icon : words;
            face.Padding = compact ? new Thickness(0) : new Thickness(16, 0, 16, 0);
            main.Width = compact ? 32 : double.NaN;
            main.ToolTip = compact ? name : null;
        };
    }

    // A box with an arrow leaving it at the top right, in the 24 unit box of AgendaDraw.Icon: an opening main button ("打开应用",
    // "打开邮箱") where its words do not fit.
    private const string OpenIcon = "M14 4h6v6M20 4l-8.5 8.5M18 14v4.5a1.5 1.5 0 0 1-1.5 1.5h-11A1.5 1.5 0 0 1 4 18.5v-11A1.5 1.5 0 0 1 5.5 6H10";

    // A planner reminder's buttons on this panel: "查看日程" opens the planner here; "稍后提醒" offers when to remind again (5 or 10
    // minutes, or at the start while it is more than a minute away).
    private Button ReminderButton(Notice notice, NoticeAction action, bool main)
    {
        if (action.Key != AgendaReminders.SnoozeAction)
            return PillButton(action.Label, action.Label, () => { AgendaReminderAction(notice, action.Key); RenderNotices(); }, primary: main);
        Button? button = null;
        button = PillButton(Loc.T("稍后提醒", "Remind later"), Loc.T("稍后提醒", "Remind later"), () =>
        {
            var menu = NewMenu();
            void Later(TimeSpan delay, DateTime? at = null) { AgendaReminderAction(notice, action.Key, delay, at); RenderNotices(); }
            menu.Items.Add(Item(Loc.T("5 分钟后", "In 5 minutes"), () => Later(TimeSpan.FromMinutes(5))));
            menu.Items.Add(Item(Loc.T("10 分钟后", "In 10 minutes"), () => Later(TimeSpan.FromMinutes(10))));
            if (notice.Timing?.StartsAt is { } start && start - DateTimeOffset.Now > TimeSpan.FromMinutes(1))
                menu.Items.Add(Item(Loc.T("开始时", "At the start"), () => Later(TimeSpan.Zero, start.LocalDateTime)));
            OpenMenu(menu, button!);
        }, primary: main);
        return button;
    }

    // "挂断" (red), "语音接听" (where the call window offers to answer a video call with voice only) or "接听" (the main button) of
    // a ringing call. Pressed, each waits for the call's window; where its button did not take effect, the button says so for a
    // moment and the call is left to the application.
    private Button AnswerButton(Notice notice, NoticeCenter center, CallAnswer answer)
    {
        bool accept = answer != CallAnswer.Decline;
        string name = answer switch { CallAnswer.Decline => Loc.T("挂断", "Decline"), CallAnswer.Voice => Loc.T("语音接听", "Answer with voice"), _ => Loc.T("接听", "Answer") };
        Button? button = null;
        bool busy = false;
        button = PillButton(name, name, async () =>
        {
            if (busy) return;
            busy = true;
            bool done = await center.AnswerAsync(notice, answer);
            busy = false;
            if (done) { RenderNotices(); return; }
            string said = accept ? Loc.T($"未能接听，请在{notice.AppName}中操作", $"Could not answer; use {notice.AppName}") : Loc.T($"未能挂断，请在{notice.AppName}中操作", $"Could not decline; use {notice.AppName}");
            void Say(string words) { if (((Border)button!.Content).Child is InkCentredText label) label.Text.Text = words; AutomationProperties.SetName(button!, words); }
            Say(said);
            var back = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            back.Tick += (_, _) => { back.Stop(); Say(name); };
            back.Start();
        }, primary: answer == CallAnswer.Accept, fill: answer == CallAnswer.Decline ? PanelTheme.Hex("danger") : null);
        return button;
    }

    // A round button that shows only a glyph of the system's icon font.
    private static Button GlyphPill(string glyph, string name, Action click)
    {
        var button = PillButton("", name, click);
        var face = (Border)button.Content;
        face.Child = new BrowserLabel { Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 13, Foreground = UI.Brush(UI.Primary), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        face.Padding = new Thickness(0); button.Width = 32; button.ToolTip = name;
        return button;
    }

    // What "copy" puts on the clipboard: the notice's words as the page shows them (a verification code stays hidden; it has its
    // own button), and under them the other messages of the conversation, oldest first.
    private string CopyText(Notice notice, IReadOnlyList<Notice> group)
    {
        var lines = group.Where(n => n.Body.Length > 0).OrderBy(n => n.ReceivedAt).Select(n => NoticeCodes.Words(n, Settings.CodesHidden).Body).ToList();
        if (lines.Count == 0) lines.Add(NoticeCodes.Words(notice, Settings.CodesHidden).Title);
        return string.Join(Environment.NewLine, lines);
    }

    // True when the text is on the clipboard; another application may hold the clipboard for a moment.
    private static bool CopyWords(string text)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try { Clipboard.SetDataObject(new DataObject(DataFormats.UnicodeText, text), true); return true; }
            catch (System.Runtime.InteropServices.ExternalException) { Thread.Sleep(30); }
        }
        return false;
    }

    // Says on the button whether the copy worked, for the eye and for a screen reader, then goes back to its name.
    private static void SayCopied(Button button, bool done, string name)
    {
        string said = done ? Loc.T("已复制", "Copied") : Loc.T("复制失败，请再点一次", "Copy failed; click again");
        button.ToolTip = said; AutomationProperties.SetName(button, said);
        if (((Border)button.Content).Child is TextBlock glyph) glyph.Text = done ? "" : "";
        var back = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        back.Tick += (_, _) => { back.Stop(); button.ToolTip = name; AutomationProperties.SetName(button, name); if (((Border)button.Content).Child is TextBlock block) block.Text = ""; };
        back.Start();
    }

    // Copies the code on the user's click and says so on the button, for the eye and for a screen reader, then goes back to its name.
    private static void CopyCode(Button button, string text, string label)
    {
        bool done = NoticeCodeClipboard.Copy(text);
        string said = done ? Loc.T("已复制", "Copied") : Loc.T("复制失败，请再点一次", "Copy failed; click again");
        void Say(string words) { if (((Border)button.Content).Child is TextBlock block) block.Text = words; AutomationProperties.SetName(button, words); }
        Say(said);
        var back = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        back.Tick += (_, _) => { back.Stop(); Say(label); };
        back.Start();
    }

    // A button of the page in its states: paint(over, down) is called as the pointer enters, leaves, presses and releases, so that
    // each state takes its own color from the theme (hover, pressed, selected) instead of one fill for all of them.
    private static void Feel(Button button, Action<bool, bool> paint)
    {
        bool over = false, down = false;
        button.MouseEnter += (_, _) => paint(over = true, down);
        button.MouseLeave += (_, _) => paint(over = false, down = false);
        button.PreviewMouseLeftButtonDown += (_, _) => paint(over, down = true);
        button.PreviewMouseLeftButtonUp += (_, _) => paint(over, down = false);
    }

    // A capsule button of the design: 32 high, the main one in the text color with the surface's color on it. Its words are centred
    // by their letters as drawn and on whole device pixels (AgendaDraw.Label), as the planner's buttons are.
    // fill: a color of its own (the red of "挂断"), with the words in the panel's surface color as on the main button.
    private static Button PillButton(string text, string name, Action click, bool primary = false, string? fill = null)
    {
        string rest = fill ?? (primary ? UI.Primary : UI.Fill);
        bool solid = primary || fill is not null;
        var face = new Border { CornerRadius = new CornerRadius(PanelTheme.Corner(16)), Background = UI.Brush(rest), Padding = new Thickness(16, 0, 16, 0), Height = 32 };
        var label = AgendaDraw.Label(text, 12.5, solid ? PanelTheme.Hex("surface") : UI.Primary, FontWeights.SemiBold);
        label.HorizontalAlignment = HorizontalAlignment.Center;
        face.Child = label;
        label.FitHeight(face, 32);
        var button = new Button { Content = face, Cursor = Cursors.Hand, Margin = new Thickness(0, 0, 8, 0), FocusVisualStyle = (Style)Application.Current.FindResource("PanelPillKeyboardFocus"), Template = NoticeButtonTemplate };
        if (primary) button.Margin = new Thickness(0);
        // Under the pointer the main button dims a little, the others take the selected fill; pressed, the main one dims more and
        // the others take the pressed fill.
        Feel(button, (over, down) =>
        {
            if (solid) face.Opacity = down ? .76 : over ? .88 : 1;
            else face.Background = UI.Brush(down ? PanelTheme.Hex("pressed") : over ? UI.FillSelected : rest);
        });
        button.Click += (_, _) => click();
        AutomationProperties.SetName(button, name);
        return button;
    }

    private void ClearNoticeColumns()
    {
        _waitingPlates.Clear(); _focusGlow = null; _focusTimes.Clear(); _focusWords.Clear(); _focusScroll = null;
        _refreshAllRead = null; _liveRows.Clear(); _pageRows.Clear(); _pageEmpty = null; _pageScroll = null;
        _noticeBatches?.Cancel(); _noticeBatches = null;
        _wordBatches?.Cancel(); _wordBatches = null;
    }

    // ----- The list column -----

    // Rows built at once when the list is drawn, and rows added per background pass afterwards (a long list built whole took the
    // page's first frame well past a frame). A page built again, or released, drops what is left.
    private const int InitialNoticeRows = 8, NoticeBatchSize = 3;
    private RowBatches<Notice>? _noticeBatches;

    // Until when the rows and words still to build wait (Environment.TickCount64): the page has just come into view by the page
    // switch or the opening, whose motion they would hold up. Built from the first frame on, the passes took most of each frame of
    // the switch's motion (ReadmeMedia page-switch-perf, 2026-11-30: 200 to 400 ms in all), and the motion stuttered.
    private long _noticeRowsAt;

    private void PostNoticeRows(Action pass)
    {
        long wait = _noticeRowsAt - Environment.TickCount64;
        if (wait <= 0) { Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, pass); return; }
        var timer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromMilliseconds(wait) };
        timer.Tick += (_, _) => { timer.Stop(); pass(); };
        timer.Start();
    }

    // holdHeight: the height of the list this one replaces on screen. The list keeps at least that height until its last rows have
    // arrived, so that the scroll bar does not grow long with the first rows and shrink as the rest come.
    private FrameworkElement ListColumn(NoticeCenter center, Notice focus, DateTimeOffset now, string? refocus, bool restoreScroll, double holdHeight = 0)
    {
        // The turns of the session in the focus, in place of the notices (its clock button).
        if (_turnsOf is { } turnsOf)
        {
            if (IsSession(focus) && focus.ReplaceKey == turnsOf && SessionOf(focus) is { } shownSession) { _pageListed = []; return TurnsColumn(shownSession, now); }
            _turnsOf = null; _turnShown = 0;
        }
        var column = new DockPanel { Margin = new Thickness(0, 4, 0, 0) };
        // The hairline on its left can be dragged (NoticeListDivider).
        var border = new Border { BorderBrush = UI.Brush(UI.Hairline), BorderThickness = new Thickness(1, 0, 0, 0), Padding = new Thickness(ListPadding, 0, 0, 0), Child = new Grid { Children = { column, NoticeListDivider() } } };
        // The title, its count and the tools on one line; when the column is too narrow for that the count goes under them (NoticeHead).
        var head = new NoticeHead();
        DockPanel.SetDock(head, System.Windows.Controls.Dock.Top); column.Children.Add(head);
        var family = _noticeFamily;
        // "Agent" lists the sessions: its head says how many, and under it how many are in each state.
        bool sessionsHead = family == NoticeFamily.Agents;
        head.Children.Add(UI.Fixed(sessionsHead ? Loc.T("会话", "Sessions") : Loc.T("通知", "Notices"), 15, 20, UI.Primary, FontWeights.SemiBold));
        var listed = Listed(center, out var sessions);
        bool searching = _searchTerms.Count > 0;
        string label = NoticeFamilies.Label(family);
        string count;
        if (sessionsHead && !searching)
            count = Loc.T($"{sessions.Count} 个", Loc.Count(sessions.Count, "session", "sessions"));
        else if (searching)
        {
            // The notices found, every one of a conversation counted, as the day's count counts them.
            int found = _conversations.Values.Sum(conversation => conversation.Count);
            count = family == NoticeFamily.All ? Loc.T($"找到 {found} 条", $"{found} found")
                : Loc.T(Inline(label).TrimStart() + $"中找到 {found} 条", $"{found} found in {label}");
        }
        else
        {
            // A session counts once, in place of its notices.
            int today = center.Hub.Notices.Count(n => Today(n) && NoticeFamilies.In(n, family) && SessionOfHook(n, sessions) is null)
                + (family is NoticeFamily.All or NoticeFamily.Agents ? sessions.Count : 0);
            count = Loc.T($"今天 {today} 条", $"{today} today");
        }
        if (center.Paused && center.Settings.NoticesPausedUntil is { } until) count += Loc.T($" · 暂停至 {until.ToLocalTime():HH:mm}", $" · paused until {until.ToLocalTime():HH:mm}");
        else if (center.Quiet) count += Loc.T(" · 安静中", " · quiet");
        if (_noticeSyncSaid is { } said) count = said;
        var countText = UI.Centered(count, 11.5, UI.Tertiary);
        countText.TextWrapping = TextWrapping.Wrap; countText.LineHeight = NoticeLines.CountLine; countText.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        head.Children.Add(countText);
        head.Children.Add(HeadTools(center, sessionsHead));
        if (sessionsHead && sessions.Count > 0) column.Children.Add(SessionSummary(sessions.Values));

        // The rows out of view are not laid out again for every width of a drag (ViewportStack).
        var list = new ViewportStack { Margin = new Thickness(0, 0, 0, FadeHeight) };
        KeyboardNavigation.SetDirectionalNavigation(list, KeyboardNavigationMode.Contained);
        // The rows shown: the first page, or as many as were shown before under the same filter (ShownRows); another filter
        // starts again from the first page.
        var filter = NoticeFilter;
        if (_shownFilter != filter) { _shownFilter = filter; _noticeShown = NoticePageFocus.PageRows; _pageListed = []; }
        var rows = ShownRows(listed, focus, refocus);
        _moreNoticeRows = listed.Count > rows.Count;
        _pageListed = rows; _noticeShown = Math.Max(_noticeShown, rows.Count);
        // Keep the full extent when restoring a scroll offset. Build through the keyboard row
        // before requesting focus, even when that row is below the initial batch.
        int keyboardIndex = refocus is null ? -1 : rows.FindIndex(notice => notice.Id == refocus);
        // Built while the panel is closed (PrebuildNotices), the page builds the selected row at once too, so that the list can move
        // to it before the panel opens (ScrollListToFocus). Built on screen (the panel opening on a page that changed since, or
        // the page switched to), it keeps to the first rows: building and laying out every row down to one far down held the
        // opening's first frame about half as long again (notice-perf "late deep", 64 to 95 ms); the list moves to the row
        // once a later batch has built it (AddNoticeRow).
        string focusConversation = Conversation(focus);
        int focusIndex = !_expanded && !_preview ? rows.FindIndex(notice => Conversation(notice) == focusConversation) : -1;
        int first = restoreScroll ? rows.Count : Math.Min(rows.Count, Math.Max(InitialNoticeRows, Math.Max(keyboardIndex, focusIndex) + 1));
        // A later batch can bring the page's first live row: WatchPageLive after each, or nothing would follow the tick.
        RowBatches<Notice>? batches = null;
        batches = new RowBatches<Notice>(rows, (i, notice) => AddNoticeRow(list, i, notice, i < first ? now : DateTimeOffset.UtcNow),
            PostNoticeRows, NoticeBatchSize,
            () => { WatchPageLive(); if (batches is { Pending: false }) list.ClearValue(MinHeightProperty); });
        _noticeBatches = batches;
        batches.Start(first);
        if (holdHeight > 0 && batches.Pending) list.MinHeight = holdHeight;
        if (listed.Count == 0)
        {
            string nothing = searching ? NothingFound(family, label) : family == NoticeFamily.Agents && _sessionRank is { } rank ? NoSessionsIn(rank, NoticeUnread)
                : NoticeUnread ? (family == NoticeFamily.Agents ? Loc.T("没有未读的会话", "No unread sessions") : Loc.T("没有未读的通知", "No unread notices")) : NothingListed(family);
            var none = UI.Fixed(nothing, 12, 18, UI.Tertiary);
            none.TextTrimming = TextTrimming.CharacterEllipsis;
            none.Margin = new Thickness(8, 6, 0, 0); list.Children.Add(none);
            // Nothing in one family: the same words looked for in every notice, the query kept.
            if (searching && family != NoticeFamily.All)
            {
                var everywhere = PageButton(Loc.T("在全部通知中搜索", "Search all notices"), () => ChooseFamily(NoticeFamily.All));
                everywhere.HorizontalAlignment = HorizontalAlignment.Center; everywhere.Margin = new Thickness(0, 10, 0, 12);
                list.Children.Add(everywhere);
            }
        }
        // The keyboard on the last row shown: the next page comes, as for a scroll to the end.
        list.GotKeyboardFocus += (_, e) =>
        {
            if (_pageRows.Count > 0 && _pageRows.Count == _pageListed.Count && e.NewFocus is DependencyObject on
                && (ReferenceEquals(on, _pageRows[^1].Row) || _pageRows[^1].Row.IsAncestorOf(on))) ShowMoreNotices();
        };
        // The rows' fill reaches 8 beyond the title on the left, so that their icons line up with it. The scroll viewer itself reaches
        // out, not the list in it: the viewer clips what lies beyond its bounds, and cut the rows' rounded left edge flush to their icons.
        // The space under the header lies outside the viewer too: inside it, the space scrolled away with the rows, and a scrolled
        // list was cut flush to the header.
        var scroll = new ScrollViewer { Content = list, Margin = new Thickness(-8, sessionsHead ? 5 : NoticeListGap, 0, 0), VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false, PanningMode = PanningMode.VerticalOnly };
        // With rows enough to scroll the list keeps the wheel; a short or empty list lets it through to the panel (PassWheel).
        _pageScroll = PassWheel(scroll);
        // Scrolled to within a view's height of the end, the list adds its next page (ShowMoreNotices).
        scroll.ScrollChanged += (_, e) =>
        {
            if (ReferenceEquals(e.OriginalSource, scroll) && scroll.ViewportHeight > 0 && scroll.ScrollableHeight - scroll.VerticalOffset <= scroll.ViewportHeight) ShowMoreNotices();
        };
        // The list fades out at its foot into the panel, by a mask that is the same on every material (NoticeFade); the free
        // space under the last row is as high as the fade.
        NoticeFade.Rows(scroll, list, FadeHeight);
        column.Children.Add(scroll);
        return border;
    }

    private void AddNoticeRow(Panel list, int index, Notice notice, DateTimeOffset now)
    {
        bool selected = RowSelected(notice);
        var (row, select, retime) = Row(notice, now, selected);
        list.Children.Insert(index, row);
        _pageRows.Add((notice, notice.Revision, RowKey(notice, now), RowTime(notice, now), row, select, retime));
        // The page came into view with the selected row still to build: the list moves to it now that it is built.
        if (selected && _scrollToFocusPending) { _scrollToFocusPending = false; ScrollListToFocus(); }
    }

    // The page came into view on screen before its selected row was built (ListColumn).
    private bool _scrollToFocusPending;

    // The notice the list's rows were drawn around: the rows of its conversation have the selected fill. Rows that later batches
    // add read it, so that they follow a focus picked while they were still being built.
    private Notice? _rowsFocus;
    private bool RowSelected(Notice notice) => _rowsFocus is { } focus && Conversation(notice) == Conversation(focus);

    // A row was picked: only the focus column is built again, and the rows change their fill in place. Building the whole page
    // again rebuilt the list too: at the top it came back with only its first rows, and the scroll bar grew long and shrank as
    // the rest arrived; scrolled down it built every row at once, which held the click for a while.
    private void PickNotice(Notice notice)
    {
        var center = _app.Notices;
        var before = FocusedNotice(center);
        // The conversation marked unread in the focus, picked: it is read now.
        if (_keptUnread is { } kept && Conversation(notice) == kept)
        {
            _keptUnread = null;
            _noticeFocus = notice.Id;
            RenderNotices();
            return;
        }
        bool inPlace = NoticesContent.Visibility == Visibility.Visible && _pageScroll is not null && NoticesContent.Children.Count == 2
            && _pageKey == NoticePageKey(center) && FitNoticeLayout();
        _noticeFocus = notice.Id;
        if (!inPlace) { RenderNotices(); return; }
        var focus = FocusedNotice(center);
        if (focus is null) { RenderNotices(); return; }
        if (ReferenceEquals(focus, before)) return;
        _noticesPrebuilt = false;
        var now = DateTimeOffset.UtcNow;
        MarkReadOnPage(center, focus);
        KeepNoticeForm(focus);
        SwapFocusColumn(focus, center, now, keepPlace: false);
        // The rows: the selected fill moves; a row whose words changed (its conversation was read, so its dot goes) is built again.
        _rowsFocus = focus;
        Listed(center);
        for (int i = 0; i < _pageRows.Count; i++)
        {
            var (shown, revision, key, _, _, select, _) = _pageRows[i];
            if (shown.Revision == revision && RowKey(shown, now) == key) { select(RowSelected(shown)); RetimeRow(i, now); }
            else RebuildRow(i, now);
        }
        _pageKey = NoticePageKey(center);
        WatchPageLive();
        _refreshAllRead?.Invoke();
    }

    // An empty list under the source filter: what the family has none of.
    private static string NothingListed(NoticeFamily family) => family switch
    {
        NoticeFamily.Apps => Loc.T("没有应用通知", "No app notices"),
        NoticeFamily.Agents => Loc.T("没有 Agent 会话", "No agent sessions"),
        NoticeFamily.Mail => Loc.T("没有邮件", "No mail"),
        _ => Loc.T("没有通知", "No notices")
    };

    // A search that found nothing, with what was looked for (cut when long) and where.
    private string NothingFound(NoticeFamily family, string label)
    {
        string query = NoticeQuery.Trim();
        if (query.Length > 16) query = query[..(char.IsHighSurrogate(query[14]) ? 14 : 15)] + NoticeSearch.Ellipsis;
        return family == NoticeFamily.All ? Loc.T($"没有找到“{query}”", $"Nothing found for “{query}”")
            : Loc.T(Inline(label).TrimStart() + $"中没有找到“{query}”", $"Nothing found for “{query}” in {label}");
    }

    private static Button IconToggle(string glyph, string name, Action click)
    {
        var face = new Border { CornerRadius = new CornerRadius(6), Width = 24, Height = 20, Background = UI.Brush("Transparent") };
        face.Child = new BrowserLabel { Text = glyph, FontFamily = NoticeIconFont, FontSize = 12, Foreground = UI.Brush(UI.Secondary), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var button = new Button { Content = face, Cursor = Cursors.Hand, ToolTip = name, FocusVisualStyle = (Style)Application.Current.FindResource("PanelKeyboardFocus"), Template = NoticeButtonTemplate };
        Feel(button, (over, down) => face.Background = UI.Brush(down ? PanelTheme.Hex("pressed") : over ? PanelTheme.Hex("hover") : "Transparent"));
        button.Click += (_, _) => click();
        AutomationProperties.SetName(button, name);
        return button;
    }

    private double EmptyWidth => Math.Max(200, ContentCanvas.Width - 60);

    // No notices at all: what the page is for, whether notices are being received, and the way to the settings.
    private FrameworkElement Empty(NoticeCenter center)
    {
        var empty = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, MaxWidth = EmptyWidth, Margin = new Thickness(0, 0, 0, 14) };
        var bell = new Grid { Width = 36, Height = 36, HorizontalAlignment = HorizontalAlignment.Center };
        bell.Children.Add(new Border { CornerRadius = new CornerRadius(10), Background = UI.Brush(UI.Fill) });
        // The notices tab's bell (MainWindow.xaml, NoticesBell), drawn at 20 DIP.
        var glyph = new Viewbox
        {
            Width = 20, Height = 20, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false,
            Child = new Grid { Width = 16, Height = 16, Children = { new Path { Data = NoticesBell.Data, Stretch = Stretch.None, Stroke = UI.Brush(UI.Secondary), StrokeThickness = 1 } } }
        };
        bell.Children.Add(glyph);
        empty.Children.Add(bell);
        var title = UI.Fixed(Loc.T("今天还没有通知", "No notices today"), 19, 26, UI.Primary, FontWeights.SemiBold); title.HorizontalAlignment = HorizontalAlignment.Center; title.Margin = new Thickness(0, 16, 0, 0);
        empty.Children.Add(title);
        string where = Collapsed.Style switch { CompactStyle.Notch => Loc.T("刘海", "the notch"), CompactStyle.Capsule => Loc.T("胶囊", "the capsule"), _ => Loc.T("指示条", "the indicator") };
        var hint = UI.Line(Loc.T($"新通知到达时{where}会闪动，鼠标移上去即可在这里查看", $"When a notice arrives, {where} flashes; rest the pointer on it to see it here"), 12.5, UI.Tertiary);
        hint.TextWrapping = TextWrapping.Wrap; hint.TextAlignment = TextAlignment.Center; hint.Margin = new Thickness(0, 5, 0, 0);
        empty.Children.Add(hint);
        var (state, color) = center.WindowsState switch
        {
            NoticeSourceState.NeedsAccess => (Loc.T("尚未允许读取 Windows 通知", "Access to Windows notifications is not allowed yet"), PanelTheme.Hex("danger")),
            NoticeSourceState.Denied => (Loc.T("Windows 已拒绝通知访问，可在系统隐私设置中开启", "Windows denies access to notifications; it can be allowed in Windows' privacy settings"), PanelTheme.Hex("danger")),
            NoticeSourceState.Off => (Loc.T("未接收 Windows 应用通知", "Not receiving Windows notifications"), UI.Tertiary),
            _ => (Loc.T("正在接收 Windows 应用通知", "Receiving Windows notifications"), CallColor)
        };
        if (_noticeSyncSaid is { } said) state = said;
        var status = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 14, 0, 0) };
        status.Children.Add(new Ellipse { Width = 6, Height = 6, Fill = UI.Brush(color), Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center });
        status.Children.Add(UI.Fixed(state, 11.5, 16, UI.Tertiary));
        empty.Children.Add(status);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 18, 0, 0) };
        if (center.WindowsState != NoticeSourceState.Off)
            buttons.Children.Add(PillButton(Loc.T("同步 Windows 通知", "Sync Windows notifications"), Loc.T("同步 Windows 通知", "Sync Windows notifications"), () => _ = SyncWindowsNotices()));
        buttons.Children.Add(PillButton(Loc.T("通知设置", "Notice settings"), Loc.T("通知设置", "Notice settings"), () => _app.OpenSettingsPage(SettingsWindow.NoticesSettingsPage)));
        empty.Children.Add(buttons);
        return empty;
    }

    // The room a row's bin takes at the right of the title line: its 22 DIP, less the 3 it reaches into the row's padding.
    private const double BinRoom = 19;

    // The most characters of a row's preview: more than the widest list fits at its narrowest letters (about 3 DIP at 12).
    private const int PreviewLength = 160;

    // A row of the list: the icon with a dot while unread, the title and when, and a line of preview.
    // Returns the row and what gives it the selected fill or takes it away.
    private (FrameworkElement Row, Action<bool> Select, Action<DateTimeOffset> Retime) Row(Notice notice, DateTimeOffset now, bool selected)
    {
        var row = new Border { CornerRadius = new CornerRadius(PanelTheme.Corner(10)), Padding = new Thickness(8, 7, 8, 7), Background = UI.Brush(selected ? UI.FillSelected : "Transparent"), Cursor = Cursors.Hand };
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        row.Child = grid;
        var icon = new Grid { Width = 24, Height = 24, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
        icon.Children.Add(NoticePlate(notice, 24));
        // The unread dot has a ring in the color of what is behind it, which is the row's own fill (it changes with the row's state).
        Ellipse? dot = null;
        var (count, fresh) = ConversationOf(notice);
        if (fresh)
            icon.Children.Add(dot = new Ellipse { Width = 9, Height = 9, Fill = UI.Brush(notice.Call ? CallColor : UnreadColor), StrokeThickness = 2,
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, -3, -3, 0), IsHitTestVisible = false });
        grid.Children.Add(icon);
        // The title, the time and a line of preview; the time moves under a title it would leave too short (NoticeRowTexts).
        var texts = new NoticeRowTexts { Opacity = ShownPresent(notice) ? 1 : .78 };
        Grid.SetColumn(texts, 1); grid.Children.Add(texts);
        var codeWords = NoticeCodes.Words(notice, Settings.CodesHidden);
        // While a search is typed: what it found, marked, in the words the row shows (hidden codes stay dots).
        NoticeHit? hit = null;
        if (_searchTerms.Count > 0)
        {
            double room = PreviewRoom();
            hit = NoticeSearch.Hit(codeWords.Title, codeWords.Body, notice.AppName, notice.Context, _searchTerms, text => TextWidth(text, 12, FontWeights.Normal) <= room, PreviewLength);
        }
        var title = IslandNotice.Directed(UI.Fixed(codeWords.Title.Length > 0 ? codeWords.Title : notice.AppName, 12.5, NoticeLines.RowTitleLine, UI.Primary, FontWeights.SemiBold));
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        if (hit is { TitleMarks.Count: > 0 }) { title.Text = ""; AddMarked(title.Inlines, hit.Title, hit.TitleMarks); }
        if (codeWords.HasCode && notice.Title.Length > 0) AutomationProperties.SetName(title, codeWords.SpokenTitle);
        texts.Children.Add(title);
        // A conversation's row says how many notices it stands for, before the time of its newest.
        string When(DateTimeOffset at) => (count > 1 ? Loc.T($"{count} 条 · ", $"{count} · ") : "") + NoticeText.Relative(notice.ReceivedAt, at);
        var when = UI.Fixed(When(now), 11, NoticeLines.RowTitleLine, UI.Tertiary);
        texts.Children.Add(when);
        // A session's row says its state, in the state's color, and its folder (MainWindow.NoticeSessions.cs).
        var session = IsSession(notice) ? SessionOf(notice) : null;
        string preview = session is not null ? (session.Project.Length > 0 ? session.Project : session.Name)
            : notice.Body.Length > 0 ? NoticeText.Summary(codeWords.Body) : notice.AppName;
        // A cut line is laid out whole at every width of a drag; more than a row can show only costs time.
        if (preview.Length > PreviewLength) preview = preview[..(char.IsHighSurrogate(preview[PreviewLength - 1]) ? PreviewLength - 1 : PreviewLength)];
        var second = new BrowserLabel { FontFamily = UI.PanelFont, FontSize = 12, LineHeight = NoticeLines.RowPreviewLine, Foreground = UI.Brush(UI.Secondary), TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap };
        var (status, color) = session is not null ? SessionWord(session) : notice.Call ? (Loc.T("来电", "Call"), CallColor) : notice.Category == NoticeCategory.Error ? (NoticeText.CategoryName(notice.Category), PanelTheme.Hex("danger"))
            : notice.Category == NoticeCategory.Warning ? (NoticeText.CategoryName(notice.Category), WaitColor) : ("", "");
        if (status.Length > 0) second.Inlines.Add(new System.Windows.Documents.Run(status + " · ") { Foreground = UI.Brush(color) });
        if (NoticeClock.Live(notice.Timing, now, TimeZoneInfo.Local) is { } live) second.Inlines.Add(new System.Windows.Documents.Run(live + " · ") { Foreground = UI.Brush(UI.Reminder) });
        AddNoticeAgendaMark(second, notice, now);
        if (hit is not null) AddMarked(second.Inlines, hit.Preview, hit.PreviewMarks);
        // Text reads empty while the line holds only runs added above (a state, a live time, an agenda mark): setting it would
        // replace them, so the preview goes in as a run after them.
        else if (second.Inlines.Count == 0) second.Text = preview;
        else second.Inlines.Add(new System.Windows.Documents.Run(preview));
        IslandNotice.Directed(second);
        if (codeWords.HasCode && notice.Body.Length > 0) AutomationProperties.SetName(second, (status.Length > 0 ? status + ", " : "") + NoticeText.Summary(codeWords.SpokenBody));
        texts.Children.Add(second);
        // Under the pointer a bin stands at the right end of the title line, in the time's place: it deletes what the row stands
        // for, as the delete of its menu does. The title leaves it room (NoticeRowTexts.EndRoom), also where the time sits under it.
        var binGlyph = MenuGlyph(BinIcon, UI.Secondary); binGlyph.Margin = new Thickness(0); binGlyph.HorizontalAlignment = HorizontalAlignment.Center;
        binGlyph.LayoutTransform = new ScaleTransform(13 / 16.0, 13 / 16.0);
        var bin = new Border { Width = 22, Height = 22, CornerRadius = new CornerRadius(PanelTheme.Corner(6)), Child = binGlyph, Cursor = Cursors.Hand,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, (NoticeLines.RowTitleLine - 22) / 2, -3, 0),
            Visibility = Visibility.Collapsed };
        Grid.SetColumnSpan(bin, 2); grid.Children.Add(bin);
        AutomationProperties.SetName(bin, Loc.T("删除", "Delete"));
        // The row's states: the chosen one has the selected fill, one under the pointer the hover fill, one being pressed the pressed
        // fill. Its time is drawn in the secondary text on any of them (the tertiary text is not held to 4.5:1 on those fills).
        bool over = false, down = false;
        // While the row's menu is open the row stays lit, though the pointer is on the menu (as a shelf row does, AttachRow).
        ContextMenu? heldBy = null;
        void Paint()
        {
            string? fill = down ? "pressed" : selected ? "fillSelected" : over ? "hover" : null;
            row.Background = UI.Brush(fill is null ? "Transparent" : PanelTheme.Hex(fill));
            when.Foreground = UI.Brush(fill is null ? UI.Tertiary : UI.Secondary);
            dot?.Stroke = UI.Brush(RowGround(fill));
            bool shown = over && heldBy is null;
            bin.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
            bin.Background = bin.IsMouseOver ? UI.Brush(PanelTheme.Hex("pressed")) : Brushes.Transparent;
            binGlyph.Stroke = UI.Brush(bin.IsMouseOver ? UI.Primary : UI.Secondary);
            texts.EndRoom = shown ? BinRoom : 0;
            BrowserLabel.RefreshBackground(texts);
        }
        Paint();
        bin.MouseEnter += (_, _) =>
        {
            AutomationProperties.SetName(bin, RowDeleteName(notice));
            Paint();
        };
        bin.MouseLeave += (_, _) => Paint();
        bin.MouseLeftButtonDown += (_, e) => e.Handled = true;
        bin.MouseLeftButtonUp += (_, e) => { e.Handled = true; DeleteFromRow(notice); };
        row.MouseEnter += (_, _) => { over = true; Paint(); };
        row.MouseLeave += (_, _) => { over = heldBy is not null; down = false; Paint(); };
        row.PreviewMouseLeftButtonDown += (_, _) => { if (bin.IsMouseOver) return; down = true; Paint(); };
        row.MouseLeftButtonUp += (_, e) => { down = false; Paint(); PickNotice(notice); e.Handled = true; };
        // From the keyboard, once a hotkey gave the panel the keyboard (MainWindow.Hotkeys.cs): Enter or Space puts the notice in front.
        row.Focusable = true;
        row.FocusVisualStyle = (Style)Application.Current.FindResource("PanelRowKeyboardFocus");
        row.GotKeyboardFocus += (_, e) => { if (e.NewFocus == row) _focusedNotice = notice.Id; };
        void OpenRowMenu(bool atPointer)
        {
            if (RowMenu(notice) is not { } menu) return;
            heldBy = menu; over = true; Paint();
            menu.Closed += (_, _) =>
            {
                if (!ReferenceEquals(heldBy, menu)) return;
                heldBy = null; over = row.IsMouseOver; Paint();
            };
            OpenMenu(menu, row, atPointer);
        }
        row.MouseRightButtonUp += (_, e) => { e.Handled = true; OpenRowMenu(atPointer: true); };
        row.KeyDown += (_, e) =>
        {
            if (e.OriginalSource != row) return;
            // The menu key, or Shift+F10, opens the row's menu under it.
            if (e.Key == Key.Apps || e.Key == Key.F10 && Keyboard.Modifiers == ModifierKeys.Shift || e.Key == Key.System && e.SystemKey == Key.F10 && Keyboard.Modifiers == ModifierKeys.Shift)
            { OpenRowMenu(atPointer: false); e.Handled = true; return; }
            if (e.Key is not (Key.Enter or Key.Space)) return;
            PickNotice(notice); e.Handled = true;
        };
        void Name(DateTimeOffset at) => AutomationProperties.SetName(row, notice.AppName + ", " + codeWords.SpokenTitle + ", " + NoticeText.Relative(notice.ReceivedAt, at));
        Name(now);
        return (row, on => { if (selected == on) return; selected = on; Paint(); }, at => { when.Text = When(at); Name(at); });
    }

    // The relative time a row shows; the row takes a new one in place (RetimeRow), without being built again.
    private static string RowTime(Notice notice, DateTimeOffset now) => NoticeText.Relative(notice.ReceivedAt, now);

    // A relative time of the focus column's messages brought up to date.
    private static void SetTime(TextBlock when, Notice notice, DateTimeOffset now)
    {
        string text = NoticeText.Relative(notice.ReceivedAt, now);
        if (when.Text != text) when.Text = text;
    }

    // What a row's fill looks like over the panel, as an opaque color: the color behind the unread dot's ring.
    private static string RowGround(string? fill)
    {
        var surface = PanelTheme.Current.Surface;
        return (fill is null ? surface : PanelTheme.Current[fill].Over(surface)).ToString();
    }

    // Everything a row shows but its relative time (RowTime).
    private readonly record struct NoticeRowKey(bool CodesHidden, string Title, string Body, string App, string? Icon,
        string? Picture, bool SourcePresent, NoticeCategory Category, bool Call, string? Live, (int Count, bool Fresh) Conversation,
        string Agenda, string Query);
    private NoticeRowKey RowKey(Notice notice, DateTimeOffset now)
        => new(Settings.CodesHidden, notice.Title, notice.Body, notice.AppName, notice.IconRef, notice.Picture, notice.SourcePresent, notice.Category, notice.Call,
            NoticeClock.Live(notice.Timing, now, TimeZoneInfo.Local), ConversationOf(notice), NoticeAgendaRowKey(notice, now), NoticeQuery);

    // The notice whose row last had the keyboard focus, to keep it there when the page is built again.
    private string? _focusedNotice;

    private async Task OpenFromPage(Notice notice)
    {
        if (await _app.Notices.OpenAsync(notice)) { SetExpanded(false); return; }
        MessageHint(Loc.T("无法打开该应用；它可能不支持从通知启动。", "The application could not be opened; it may not support being started from a notice."));
    }

    private void MessageHint(string text)
    {
        if (NoticesContent.Children.OfType<Grid>().FirstOrDefault()?.Children.OfType<DockPanel>().FirstOrDefault() is not { } column) return;
        var hint = UI.Line(text, 11, PanelTheme.Hex("danger")); hint.TextWrapping = TextWrapping.Wrap; hint.Margin = new Thickness(0, 6, 0, 0);
        DockPanel.SetDock(hint, System.Windows.Controls.Dock.Bottom);
        column.Children.Insert(0, hint);
    }

    // Plates on the notices page still waiting for their icon. An icon that arrives fills only its own plates: rebuilding the
    // page for it would ask again for icons the cache let go of, whose arrival would rebuild it again.
    private readonly Dictionary<string, List<(Grid Plate, Notice Notice)>> _waitingPlates = new(StringComparer.Ordinal);

    // The focus column's glow and its notice: an avatar or icon that arrives after the page was drawn gives the glow its color.
    private (Border Glow, Notice Notice)? _focusGlow;

    private void PaintGlow(Border glow, Notice notice)
    {
        var color = PanelTheme.Readable(_app.Notices.Icons.GlowFor(notice, Settings.NoticeRule(notice.AppKey), NoticeLetter.ShowsPicture(notice, Settings)) ?? PanelTheme.ColorOf("textSecondary"));
        byte center = NoticeGlow.Center(new ThemeColor(255, color.R, color.G, color.B), PanelTheme.Current);
        var stops = new GradientStopCollection();
        foreach (var (offset, share) in NoticeGlow.Stops) stops.Add(new GradientStop(Color.FromArgb((byte)Math.Round(center * share), color.R, color.G, color.B), offset));
        var brush = new RadialGradientBrush(stops); brush.Freeze();
        glow.Background = brush;
    }

    private void NoticeIconLoaded(string iconRef)
    {
        NoticeStripIconLoaded(iconRef);
        if (_focusGlow is var (glow, focused) && (iconRef == focused.Picture || iconRef == focused.IconRef)) PaintGlow(glow, focused);
        if (!_waitingPlates.Remove(iconRef, out var plates)) return;
        foreach (var (plate, notice) in plates) FillPlate(plate, notice);
    }

    // The application's icon, or its letter until the icon arrives.
    private FrameworkElement NoticePlate(Notice notice, double size)
    {
        var plate = new Grid { Width = size, Height = size };
        if (!FillPlate(plate, notice))
            foreach (var reference in new[] { notice.IconRef, NoticeLetter.ShowsPicture(notice, Settings) ? notice.Picture : null })
            {
                if (reference is null || NoticeGlyphs.IsGlyphRef(reference)) continue;
                if (!_waitingPlates.TryGetValue(reference, out var plates)) _waitingPlates[reference] = plates = [];
                plates.Add((plate, notice));
            }
        return plate;
    }

    // True when the plate shows the icon; false when it shows the initial (the icon may still arrive). The focus's cover (56) holds
    // the icon on a faint plate, as the music page holds its cover; the list's rows show the icon itself.
    private bool FillPlate(Grid plate, Notice notice)
    {
        double size = plate.Width;
        bool cover = size >= 48;
        plate.Children.Clear();
        // A quota's notice shows its ring (QuotaNotices).
        if (QuotaNotices.PagePlate(notice, Settings, Look, size) is { } quota) { plate.Children.Add(quota); return true; }
        // A contact's avatar, round, as Windows shows it; on the focus's cover the application's icon sits on its corner.
        if (NoticeLetter.ShowsPicture(notice, Settings) && _app.Notices.Icons.Get(notice.Picture, out _) is { } avatar)
        {
            var face = NoticeLetter.Round(avatar, size);
            plate.Children.Add(face);
            if (cover && _app.Notices.Icons.Get(notice.IconRef, out _) is { } logo)
            {
                var small = new Image { Source = logo, Stretch = Stretch.Uniform, Width = 20, Height = 20 };
                // A 128 pixel icon drawn at 20 DIPs is jagged and blurred unless WPF scales it down with its best filter.
                RenderOptions.SetBitmapScalingMode(small, BitmapScalingMode.HighQuality);
                // The badge's frame in the surface's color sets it off from the avatar. Over a see-through surface that color would
                // show as a dark square: there the avatar is cut away where the frame lies instead (the badge's place: below).
                bool clear = Look.Translucent;
                if (clear)
                {
                    face.Clip = StreamedGeometry.From(new CombinedGeometry(GeometryCombineMode.Exclude, new RectangleGeometry(new Rect(-4, -4, size + 8, size + 8)),
                        new RectangleGeometry(new Rect(size - 20, size - 20, 24, 24), 8, 8)));
                }
                var badge = new Border { Width = 24, Height = 24, CornerRadius = new CornerRadius(8), Background = clear ? null : UI.Brush(PanelTheme.Hex("surface")), Padding = new Thickness(2),
                    HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, -4, -4), Child = small };
                plate.Children.Add(badge);
            }
            return true;
        }
        var image = _app.Notices.Icons.Get(notice.IconRef, out _);
        if (image is null)
        {
            plate.Children.Add(NoticeLetter.Plate(notice.AppName, size, PanelTheme.Readable(_app.Notices.Icons.AccentFor(notice, Settings.NoticeRule(notice.AppKey))), iconRef: notice.IconRef, look: Look));
            return false;
        }
        // The icon itself at the plate's size, with nothing behind it: on a plate of its own it read as an icon boxed into another.
        var picture = new Image { Source = image, Width = size, Height = size, Stretch = Stretch.Uniform };
        RenderOptions.SetBitmapScalingMode(picture, BitmapScalingMode.HighQuality);
        plate.Children.Add(picture);
        return true;
    }

    // A small flat button of the panel's kind.
    private static Button PageButton(string text, Action click)
    {
        var face = new Border { CornerRadius = new CornerRadius(6), Background = UI.Brush(UI.Fill), Padding = new Thickness(9, 0, 9, 0), Height = 22, Margin = new Thickness(4, 0, 0, 0) };
        face.Child = UI.InkCentered(text, 11.5, 22, UI.Secondary);
        var button = new Button { Content = face, Cursor = Cursors.Hand, FocusVisualStyle = (Style)Application.Current.FindResource("PanelKeyboardFocus"), Template = NoticeButtonTemplate };
        Feel(button, (over, down) => face.Background = UI.Brush(down ? PanelTheme.Hex("pressed") : over ? UI.FillSelected : UI.Fill));
        button.Click += (_, _) => click();
        AutomationProperties.SetName(button, text);
        return button;
    }
}
