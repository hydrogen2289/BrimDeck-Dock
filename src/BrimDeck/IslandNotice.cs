using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using BrimDeck.Core;
using BrimDeck.Core.Agenda;
using BrimDeck.Core.Notices;
using BrimDeck.Native;

namespace BrimDeck;

// One panel's arriving notices, shown on the island itself. The island keeps its size and place: it moves once like a viscous
// liquid (IslandLiquid: the capsule flings bubbles off its ends, the notch's edge ripples, the indicator beads and breathes) and
// shows the notice's icon and words inside its outline, scrolling them when they are longer than it. While the notice shows, the
// pointer resting on the island opens the panel on the notices page with this notice in front; there is no card of its own.
//
// How much of that plays follows the notice's level (NoticeLevels.Effect): a plain one only shows its words (the indicator, which
// has none, lights up once), a glowing one flashes the backlight without moving the outline (the indicator breathes), a lively
// one moves as well, one set to the liquid alone moves without the light, one set to the rebound pinches in and springs to the
// width its words ask for (IslandNotice.Rebound.cs), and one that stays until handled plays its motion again every few seconds.
//
// The window lies over the island with room around it for the ripples and the backlight, and is shown only while a notice is.
// While it shows, the island underneath is hidden (MainWindow.SetIslandCovered) and drawn here in the same outline and material.
// Like the panel, it is laid out as if the island hung from the top of the screen and drawn through the frame of the edge it
// hangs from (EdgeFrame, MainWindow.Edge.cs), so it lies over the island on every edge. The words are set the right way round
// again (Upright): on the bottom edge they read as usual, on a side edge along it, from top to bottom.
// A level-1 notice whose sender asks for a collapsed part's place (Notice.Slot) leaves the island as it is and draws over that
// part alone, in the island's material, with the words inside it. It never takes focus.
//
// The spring and liquid share a sliced background. On an opaque, solid island the moving rim, edge light and beads
// share one device-resolution buffer (IslandNotice.Liquid.cs). Materials requiring WPF brushes use DrawParts and
// DrawEdgeLight with the same ripple model. The indicator has its own bloom and droplets. NoticeFrameClock limits
// only the notification steps on fast displays. The clocks stop when the last ripple and the light have settled.
internal sealed partial class IslandNotice : Window
{
    protected override System.Windows.Automation.Peers.AutomationPeer OnCreateAutomationPeer() => new TitledWindowPeer(this);
    private static readonly Color LineFlash = Color.FromRgb(0xF5, 0xF5, 0xF7), GlowColor = Color.FromRgb(0xF0, 0xF3, 0xF8);
    // The backlight's own color (white), as the settings show it for level 3.
    internal static Color DefaultLight => GlowColor;
    // The prototype's pace and intensity (the user's call, 2026-10-30: faster looked worse than the prototype).
    private const double Pace = 1, Fury = 5;
    // The words leave quickly and arrive a little slower: the island's own content and the notice's take turns, by opacity alone.
    internal const int FadeOut = 150, FadeIn = 220;
    private readonly MainWindow _deck;
    private readonly App _app;
    private readonly Canvas _stage = new() { Background = null };
    private readonly Layer _shadow = new(kept: true), _shade = new(kept: true), _glowWide = new(kept: true), _glowCore = new(kept: true), _bloomWide = new(kept: true), _bloomMiddle = new(kept: true),
        _bloomSmall = new(kept: true), _body = new(), _parts = new(), _edge = new(kept: true), _beads = new();
    private Layer[]? _layers;
    // Back to front (see the constructor).
    private Layer[] Layers => _layers ??= [_shadow, _shade, _glowWide, _glowCore, _bloomWide, _bloomMiddle, _bloomSmall, _body, _parts, _edge, _beads];
    private readonly Border _hit = new() { Background = Brushes.Transparent, Cursor = Cursors.Hand };
    // Clipped to the island's outline (Dress), which lies within its bounds. Not ClipToBounds as well: WPF then intersects the two in a
    // CombinedGeometry that it combines afresh on every frame in which the content or the light changes.
    private readonly Canvas _content = new() { IsHitTestVisible = false, RenderTransformOrigin = new Point(.5, .5) };
    // The content's container, as see-through as the island's content (DeckSettings.CompactContentTransparency); the content's own
    // opacity is the notice's fade. The rebound's slot for the content and the pointer's area round the buttons take the same
    // opacity, as the buttons' own opacity is their fade too.
    private readonly Canvas _contentLayer = new() { IsHitTestVisible = false };
    // The notice's buttons (BuildButtons), inside the pointer's area: the pointer on one is still on the notice.
    private readonly Canvas _buttons = new() { RenderTransformOrigin = new Point(.5, .5) };
    private readonly PromptTimer _hoverOpen, _replay;
    private AttentionItem? _item;
    private CollapsedShape _shape = null!;
    private NoticeLook _look = NoticeLook.Current();
    // The display's scale the window was last dressed for.
    private double _dpi = 1;
    // The stage and the island in the frame of the edge the island hangs from (_frame), as Collapsed.Surface is given.
    private Rect _stageRect, _island;
    private EdgeFrame _frame;
    // In a part's place: the part's area in the stage, within _island; null while the notice takes the whole island.
    private Rect? _part;
    // The backlight's color of the shown item (NoticeStyle.Color for levels 2 and 3), white otherwise.
    private Color _light = GlowColor;
    private bool _leaving, _arrivedUnderPointer, _held, _awaitingStart;
    // The picture of the island's content a notice with the rebound takes over (Present, ShowIslandPicture).
    private System.Windows.Media.Imaging.BitmapSource? _enterPicture;
    private int _generation;

    // The motion: its model, what of it plays and for how long, when it started, the factor from its design size to DIPs, and the
    // shapes it draws each frame.
    private IslandLiquid? _liquid;
    private NoticeEffect _effect;
    private double _start, _t, _k, _length;
    private readonly List<IslandLiquid.Circle> _circles = [];
    private readonly List<IslandLiquid.Neck> _necks = [];
    // The island's model at rest, for what is drawn once whatever plays: the backlight's shape and the line of the edge's light.
    private IslandLiquid? _still;
    // Whether the last frame drew any of the liquid, so that the frame after the last ripple clears it; and whether the kept
    // light along the edge was last drawn along a moving outline, so that it is drawn at rest again before it shows without the liquid.
    private bool _partsDrawn, _edgeMoved;

    public IslandNotice(MainWindow deck, App app)
    {
        _deck = deck; _app = app;
        WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = Brushes.Transparent; ResizeMode = ResizeMode.NoResize;
        Topmost = true; ShowActivated = false; ShowInTaskbar = false; Title = "BrimDeck notices"; UseLayoutRounding = true;
        Content = _stage;
        // Back to front: the shadow, the shade and over it the backlight (or the indicator's bloom) behind the island, the island,
        // what the liquid pushes out of it, the light along its edge, the beads that trail the ripples, the content and the area
        // that takes the pointer.
        foreach (var layer in Layers)
        {
            // Nothing is drawn before the island has been laid out (Layout sets _shape): Prepare shows the window once, far off screen,
            // before any notice, and the layers' first render then asked for the island's form (a NullReferenceException on every start
            // that left the window shown).
            layer.Ready = () => _shape is not null;
            _stage.Children.Add(layer.Element);
        }
        foreach (var layer in new[] { _shadow, _shade, _glowWide, _glowCore, _bloomWide, _bloomMiddle, _bloomSmall, _edge }) layer.Shown = 0;
        InitReboundVisuals();
        // LiquidOverlay has already antialiased each device pixel at this monitor's DPI.
        RenderOptions.SetBitmapScalingMode(_parts, BitmapScalingMode.NearestNeighbor);
        // The content is clipped to the island's outline. It lies in a container of its own: a frame that draws anything makes
        // WPF work out the bounds of every child of the stage again, and for a clipped child that is the bounds of its clip, each
        // time. Straight under the stage, the content's clip took about a quarter of what a frame of the liquid cost this thread.
        _contentLayer.Children.Add(_content); _stage.Children.Add(_contentLayer); _stage.Children.Add(_hit);
        _hit.Child = _buttons;
        _shadow.Draw = DrawShadow; _shade.Draw = DrawShade; _glowWide.Draw = d => DrawGlow(d, wide: true); _glowCore.Draw = d => DrawGlow(d, wide: false);
        _bloomWide.Draw = d => DrawBloom(d, 3, 4); _bloomMiddle.Draw = d => DrawBloom(d, 1.5, 1.5); _bloomSmall.Draw = d => DrawBloom(d, .5, 0);
        _body.Draw = DrawBody; _parts.Draw = DrawParts; _edge.Draw = DrawEdgeLight; _beads.Draw = DrawBeads;
        // The notice lies over the island's opaque body; its words and its buttons keep ClearType under the clips that hold them.
        // Their text is laid out as the island's own (TextFormattingMode.Ideal): set to Display, the window's Chinese text was
        // drawn with uneven, jagged strokes beside the island's even ones.
        TextClarity.SetClearType(_content, true); TextClarity.SetClearType(_hit, true);
        AutomationProperties.SetName(_hit, Loc.T("通知", "Notice"));
        _hoverOpen = new(Dispatcher, () =>
        {
            _hoverOpen!.Stop();
            if (_item is not null && !_leaving && !_arrivedUnderPointer && (_hit.IsMouseOver || OverGap()))
                OpenPage(byKey: false);
        });
        // A notice that stays until handled plays its motion again while it shows.
        _replay = new(Dispatcher, () => { _replay!.Stop(); if (_item is { Persistent: true } && !_leaving && IsVisible) StartMotion(replay: true); });
        _hit.MouseEnter += (_, _) => PointerEntered();
        _hit.MouseLeave += (_, _) => { if (!OverGap()) PointerLeft(); };
        _hit.MouseLeftButtonUp += (_, e) => { e.Handled = true; if (_item is not null && !_leaving) Activate(byKey: false); };
        _hit.MouseRightButtonUp += (_, e) => e.Handled = true;
        SourceInitialized += (_, _) => WindowsHost.ConfigureOverlay(this, _app.Settings.WindowCapture);
        _app.Notices.Icons.Loaded += IconLoaded;
        Closed += (_, _) => { StopMotion(); _scrollStop?.Invoke(); _hoverOpen.Stop(); _replay.Stop(); _glowDelayTimer?.Stop(); ClearReboundSlices(); _app.Notices.Icons.Loaded -= IconLoaded; _item = null; };
        DpiChanged += (_, _) => { if (_item is not null && !_leaving) Dress(); };
    }

    // The window's handle, the theme's materials and the fonts, made beforehand while nothing moves; nothing is shown.
    internal void Prepare()
    {
        new WindowInteropHelper(this).EnsureHandle();
        Dress();
        if (IsVisible || _item is not null) return;
        double left = Left, top = Top, width = Width, height = Height, opacity = Opacity;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = -32000; Top = -32000; Width = 16; Height = 16; Opacity = 0;
        try { Show(); UpdateLayout(); Hide(); }
        finally
        {
            // A warm-up that failed half way must not leave the window shown (Covering would then hold the island's hover back).
            if (IsVisible && _item is null) Hide();
            Left = left; Top = top; Width = width; Height = height; Opacity = opacity;
        }
    }

    // True while a notice covers the island: the panel then leaves hovering to this window.
    public bool Covering => _item is not null || IsVisible && !_leaving;
    public AttentionItem? Item => _item;
    private NoticeCenter Center => _app.Notices;
    private DeckSettings Settings => _app.Settings;
    private Notice? Notice => _item?.Payload as Notice;
    private IslandForm Form => _shape.Style switch { CompactStyle.Notch => IslandForm.Notch, CompactStyle.Capsule => IslandForm.Capsule, _ => IslandForm.Line };

    // ----- Showing, updating and ending -----

    // How many notices were shown on the islands since the start (each display's counts): a measurement tells by it whether a
    // notice of the user's own arrived while it ran.
    internal static int Presented;

    public void Present(AttentionItem item)
    {
        Presented++;
        bool part = PartOf(item) is not null;
        var effect = NoticeLevels.Effect(item.Level, item.Subdued, _deck.Collapsed.Style switch { CompactStyle.Notch => IslandForm.Notch, CompactStyle.Capsule => IslandForm.Capsule, _ => IslandForm.Line },
            item.Style?.Liquid, item.Style?.Light ?? true, item.Style?.EffectiveMotion);
        bool quickFade = MotionAllowed && effect is NoticeEffect.Rebound or NoticeEffect.ReboundGlow && !part && !_deck.Frame.Across;
        // The island sprang to this notice's width and the next one does not spring: it springs back first (SpringBackForNext).
        if (IsVisible && _reboundUsed && !part && !quickFade && (_leaving && _reboundPhase == ReboundPhase.Exit || !_leaving && _item is not null && _part is null))
        {
            _item = item; _leaving = false;
            SpringBackForNext(++_generation);
            return;
        }
        if (IsVisible && _leaving && _reboundPhase == ReboundPhase.Exit)
        {
            if (!part)
            {
                double liveW = LiveReboundWidth();
                StopMotion(resetRebound: false);
                _currentWidth = liveW;
                _item = item; _leaving = false;
                int gen = ++_generation;
                Begin(continuing: true, gen);
                return;
            }
            StopMotion(resetRebound: true);
            _leaving = false;
            _deck.SetIslandCovered(false);
        }
        bool continuing = IsVisible && !_leaving && _item is not null && part == (_part is not null);
        // Another notice in place that takes the island where the one shown took a part, or the other way round: the shown one goes
        // at once and the new one starts as a new one.
        if (IsVisible && !continuing && _item is not null && !_leaving) { StopMotion(resetRebound: true); ClearContent(); _deck.SetIslandCovered(false); }
        _item = item; _leaving = false;
        int generation = ++_generation;
        int fadeOut = quickFade ? 75 : FadeOut;
        // Another notice in place: the words that show leave first. A new one: the island's own words leave first, unless the notice
        // only takes a part's place, which it covers.
        if (continuing)
        {
            _buttons.BeginAnimation(OpacityProperty, Fade(0, Soft.Enabled ? fadeOut : 0));
            _content.BeginAnimation(OpacityProperty, Fade(0, Soft.Enabled ? fadeOut : 0, () => { if (generation == _generation && _item is not null) Begin(true, generation); }));
        }
        else if (part) Begin(false, generation);
        // With the rebound the island moves at once: a picture of its content lies over it and fades as it springs (ShowIslandPicture).
        else if (quickFade)
        {
            ClearReturnSnapshot();
            if (_deck.CaptureCompactSnapshot((WindowsHost.MonitorScreen(_deck.HotkeyMonitor) ?? WindowsHost.PrimaryScreen()).Scale) is { } picture)
            {
                _enterPicture = picture;
                Begin(false, generation);
            }
            else _deck.FadeIslandContent(() => { if (generation == _generation && _item is not null) Begin(false, generation); }, fadeOut);
        }
        else _deck.FadeIslandContent(() => { if (generation == _generation && _item is not null) Begin(false, generation); }, fadeOut);
    }

    // Where a level-1 notice whose sender asks for a part shows (Notice.Slot): the part's area on the monitor, or null for the
    // whole island (another level, no part asked for or the island asked for, the indicator, or a part not on the island now).
    // The settings offer no place: notices of every level take the whole island unless their sender asks.
    // The notice's application has its own looks (NoticeAppRule.Styles): they decide over what its message asks for.
    private bool OwnLooks(AttentionItem? item) => item?.Payload is Notice notice && Settings.NoticeRule(notice.AppKey)?.Styles is not null;

    private Rect? PartOf(AttentionItem? item)
    {
        // On a side edge a part is one of the column's lines, too short for the words along the edge: the notice takes the island.
        if (item is not { Level: NoticeLevel.Plain } || _deck.Frame.Across) return null;
        var slot = (item.Payload as Notice)?.Slot is { } asked ? NoticeKeys.Part(asked) : null;
        return slot is { } part ? _deck.CompactPartBounds(part) : null;
    }

    private void Begin(bool continuing, int generation, double initialOpacity = 0)
    {
        _shape = _deck.Collapsed;
        _frame = _deck.Frame;
        bool nextRebound = UsesRebound(Played, PartOf(_item) is not null);
        // The island's own content coming back as the last notice sprang back fades out as the next one springs in (StartReboundEnter).
        // A picture of it that comes with this notice (ShowIslandPicture) takes the place of the one shown: cleared first, the
        // window showed its bare surface over the island for a frame, drawn while the backlight's pictures were made below.
        if (!(continuing && _reboundUsed && nextRebound) && _enterPicture is null) ClearReturnSnapshot();
        bool relayout = !continuing || _reboundUsed || nextRebound;
        if (continuing && relayout)
        {
            // The next notice's rebound starts from the width this one shows, in the middle of its motion too.
            if (_reboundUsed) _currentWidth = LiveReboundWidth();
            StopMotion(resetRebound: false);
        }
        if (relayout)
        {
            bool handoff = continuing && _reboundUsed && !nextRebound;
            Layout(preserveWidth: continuing && _reboundUsed);
            Dress();
            if (_enterPicture is { } picture) { if (_reboundUsed) ShowIslandPicture(picture); else ClearReturnSnapshot(); }
            _enterPicture = null;
            if (_reboundUsed && Played == NoticeEffect.ReboundGlow)
            {
                var light = Light();
                if (light != _light) { _light = light; Relight(); }
                EnsureReboundGlowSlices();
            }
            if (!continuing) _stage.Opacity = 1;
            if (!IsVisible) Show();
            // Layout has already placed the visible window. Reordering it in the middle of a
            // rebound can synchronously render a partial frame on each monitor.
            if (!handoff)
            {
                Place();
                if (VisualTreeHelper.GetDpi(this).DpiScaleX != _dpi) Dress();
                NoticeNative.BringToTop(new WindowInteropHelper(this).Handle);
            }
            // The two windows reach the screen on frames of their own: the island underneath is hidden only once this window has
            // drawn the same island over it, so no frame shows neither. In a part's place the island stays. A notice that follows
            // one withdrawn before it covered the island (Present during the rebound's leaving) covers it as a new one does.
            bool cover = _part is null && !_deck.IslandCovered;
            _awaitingStart = cover && _reboundUsed;
            if (cover)
            {
                AfterFrames(HandFrames, () =>
                {
                    if (generation == _generation && _item is not null && _part is null)
                    {
                        _deck.SetIslandCovered(true);
                        SetReboundShadowOpacity(1);
                        if (_reboundUsed) StartMotion();
                    }
                    else
                    {
                        _awaitingStart = false;
                    }
                });
            }
        }
        var cursor = CursorInStage();
        _arrivedUnderPointer = (_part ?? _island).Contains(cursor) || InHoverGap(cursor);
        NameHit();
        BuildContent();
        StopFades(_content, _buttons);
        _content.Opacity = initialOpacity;
        _buttons.Opacity = 0;
        if (_reboundUsed)
        {
            // Over an island already covered (a notice that follows another) the rebound starts at once; else once the island is
            // covered (above). Its spring is stepped frame by frame, so the frames that lay the window out cannot make it jump.
            if (!_awaitingStart) StartMotion();
        }
        else
        {
            _content.BeginAnimation(OpacityProperty, Fade(1, Soft.Enabled ? FadeIn : 0));
            _buttons.BeginAnimation(OpacityProperty, Fade(1, Soft.Enabled ? FadeIn : 0));
            // A window just shown draws its first frame late; started now, the motion would lose its first flash to that frame.
            if (continuing) StartMotion();
            else Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () => { if (generation == _generation && _item is not null) StartMotion(); });
        }
        Announce();
    }

    // The shown notice changed in place (a task's progress, another message of its conversation): its words change, the island
    // stays. One that now stays until handled starts playing again; one that no longer does plays no more.
    public void Update(AttentionItem item)
    {
        if (_item is null) return;
        // Its look changed so that it now takes the island instead of a part, or the other way round: shown again as a new one.
        if ((PartOf(item) is not null) != (_part is not null)) { Present(item); return; }
        _item = item;
        NameHit();
        if (_reboundUsed)
        {
            UpdateReboundLayout();
            return;
        }
        BuildContent();
        if (!item.Persistent) _replay.Stop();
        else if (!_replay.IsEnabled && _liquid is null && IsVisible && !_leaving) StartMotion();
    }

    // The item ended: the words leave, the island's own content lands again and the window hides.
    public void End(AttentionItem item)
    {
        if (_item is null || !ReferenceEquals(_item, item) && _item.Key != item.Key) return;
        bool reboundExit = _reboundUsed && MotionAllowed && Form is IslandForm.Notch or IslandForm.Capsule && _part is null && !_frame.Across;
        _item = null; _leaving = true;
        _hoverOpen.Stop(); _replay.Stop(); Release();
        int generation = ++_generation;
        // Ended before it had covered the island (Begin waits a few frames for that): the island still shows itself under this
        // window and there is nothing to spring back from. Played, the way back started from a black island whose content was
        // still to fade in, laid over the island for a moment.
        if (reboundExit && !_deck.IslandCovered) { Finish(); return; }
        if (reboundExit) { StartExitRebound(generation); return; }
        double fade = Soft.Enabled ? FadeOut : 0;
        if (fade <= 0) { Finish(reveal: true); return; }
        _buttons.BeginAnimation(OpacityProperty, Fade(0, fade));
        _content.BeginAnimation(OpacityProperty, Fade(0, fade, () => { if (generation == _generation && _item is null) Finish(reveal: true); }));
    }

    // The panel opens over the island: a notice on its way out goes at once.
    public void Abort()
    {
        if (_item is not null || !IsVisible) return;
        _generation++;
        Finish();
    }

    // The panel opens while a notice shows (the pointer rested on it, the hotkey): the notice goes in the same frame and the panel
    // grows from the island as usual, which has kept its outline.
    public void HandOver()
    {
        // Still waiting for the island's own words to fade (FadeIslandContent): they come back at once and the notice never shows.
        if (!IsVisible) { if (_item is not null) { _item = null; _generation++; _deck.SetIslandCovered(false); } return; }
        _item = null;
        _hoverOpen.Stop(); _replay.Stop(); Release();
        _generation++;
        Finish();
    }

    // The panel is hidden, or BrimDeck exits: a notice that still shows goes at once.
    public void Vanish() { if (IsVisible) HandOver(); }

    // The theme or the island changed while a notice shows: it is laid out and drawn again for the island as it is now.
    public void Refresh()
    {
        if (!IsVisible) return;
        if (_item is null) { Finish(reveal: true); return; }
        StopMotion(resetRebound: true);
        Layout();
        Dress();
        BuildContent();
        StopFades(_content, _buttons);
        _content.Opacity = 1;
        _buttons.Opacity = 1;
        _buttons.IsHitTestVisible = true;
        if (_reboundUsed)
        {
            _currentWidth = _targetWidth;
            _drawnWidth = _targetWidth;
            _island = ReboundRect(_currentWidth);
            UpdateReboundClips(_currentWidth);
            RedrawReboundBackdrop(force: true);
        }
    }

    // The notices hotkey with a notice on the island: the panel opens on the notices page and takes the keyboard.
    public void EnterKeyboard() { if (_item is not null) Activate(byKey: true); }

    // reveal: the notice ran out and the island takes over in place. The island shows again first and this window, drawing the same
    // island, leaves only once the island is on screen, a few frames later: the two windows reach the screen on frames of their own,
    // and leaving at once showed a frame with neither, a flash. When the panel opens instead, this window leaves at once, as the
    // panel grows from the island.
    // keepIsland: the rebound's island stays drawn at its own width until the island underneath has drawn itself (Empty).
    private void Finish(bool reveal = false, bool instantReveal = false, bool keepIsland = false)
    {
        StopMotion(resetRebound: true, keepReturn: keepIsland || reveal && instantReveal);
        _leaving = false;
        _deck.SetIslandCovered(false, reveal, instantReveal);
        // The island casts its shadow again: the frames this window still shows its picture over it cast none.
        SetReboundShadowOpacity(0);
        ClearContent();
        _buttons.Children.Clear();
        if (!reveal) { Empty(); return; }
        int generation = _generation;
        AfterFrames(HandFrames, () => { if (generation == _generation && _item is null) Empty(); });
    }

    // Releases offscreen GPU BitmapCache surfaces and cached liquid geometry while the notice window is hidden.
    internal void ReleaseGpuCaches()
    {
        if (_item is not null || _leaving || IsVisible) return;
        foreach (var layer in Layers) layer.ReleaseCache();
        ClearReboundSlices();
        ReboundSlices.ClearCaches();
        ClearReturnSnapshot();
        _still = null; _rest = null; _restRim = null; _sampled = null;
        _outs = []; _at = []; _normal = []; _out = []; _edgeLine = [];
        _kept.Clear(); _run.Clear();
        _overlay = null; _movingModel = null;
    }

    // A layered window keeps its last picture while hidden and shows it for a frame when shown again: emptied first, then hidden.
    private void Empty()
    {
        ClearReturnSnapshot();
        _reboundBackdrop.Visibility = Visibility.Collapsed;
        _reboundBackdrop.ClearVisuals();
        _reboundContentSlot.Visibility = Visibility.Collapsed;
        _reboundContentSlot.Clip = null;
        AttachContentHost(false);
        _stage.Opacity = 0;
        // Hidden once the empty picture has reached the screen: hidden at the next render, before it was drawn, the window kept
        // the last notice's picture (in the rebound, the island's own content it springs back to), and the next notice showed it,
        // where the window then lay, for its first frame.
        AfterFrames(HandFrames, () => { if (_item is null && !_leaving && _stage.Opacity == 0) Hide(); });
    }

    // How many display frames one window waits for the other to have drawn the island when they hand it over.
    private const int HandFrames = 3;

    private static void AfterFrames(int frames, Action done)
    {
        TimeSpan last = default;
        int seen = 0;
        EventHandler? step = null;
        step = (_, e) =>
        {
            // WPF may raise Rendering more than once for one frame.
            if (e is RenderingEventArgs args) { if (args.RenderingTime == last) return; last = args.RenderingTime; }
            if (++seen < frames) return;
            CompositionTarget.Rendering -= step;
            done();
        };
        CompositionTarget.Rendering += step;
    }

    // A click or the hotkey opens the notices page with the notice in front.
    private void Activate(bool byKey) => OpenPage(byKey, acted: true);

    private void NameHit()
    {
        if (Track is { } track) { AutomationProperties.SetName(_hit, Loc.T("正在播放：", "Now playing: ") + track.Title); return; }
        if (ClipboardNotices.Owns(Notice) || MemoryNotice.Owns(Notice))
        {
            var (title, summary) = Texts();
            AutomationProperties.SetName(_hit, summary.Length > 0 ? title + Loc.T("：", ": ") + summary : title);
            return;
        }
        AutomationProperties.SetName(_hit, Loc.T("通知", "Notice"));
    }

    // acted: a click or the hotkey, rather than the pointer resting on the notice. With the notices page switched off there is
    // nothing to open; a notice that stays until handled then ends with the click, which would otherwise do nothing.
    private void OpenPage(bool byKey, bool acted = false)
    {
        // A track change's title is not a notice: the panel opens as it does from the island itself.
        if (Track is not null) { _deck.OpenFromHotkey(byKey: byKey); return; }
        if (ClipboardNotices.Owns(Notice)) { _deck.OpenClipboardPage(byKey); return; }
        if (WeatherNotices.Owns(Notice)) { _deck.OpenWeatherWarningPage(byKey, Notice!); return; }
        // A release of memory's notice is in no list and has no page: a click ends it.
        if (MemoryNotice.Owns(Notice)) { Center.Dismiss(_deck, reportToSource: false); return; }
        if (acted && _item is { Persistent: true } && !DeckPages.Shown(Settings, DeckPage.Notices)) { Center.Dismiss(_deck, reportToSource: false); return; }
        string? id = Notice?.Id;
        _deck.OpenNoticesPage(byKey, id);
    }

    // ----- Pointer -----

    // Transparent pixels above the capsule receive no mouse events. Use the panel's existing
    // cursor checks for that strip, leaving clicks and the notice's buttons where they are.
    private bool InHoverGap(Point point)
    {
        if (_shape?.Style != CompactStyle.Capsule || point.Y >= _restIsland.Top) return false;
        var zone = _deck.CompactHoverZone;
        if (zone.Y >= _shape.Surface.Y || point.Y < zone.Y - _stageRect.Y) return false;
        var body = _part ?? (_reboundUsed ? ReboundRect(LiveReboundWidth()) : _island);
        return point.X >= body.Left && point.X < body.Right;
    }

    private bool OverGap() => IsVisible && _shape?.Style == CompactStyle.Capsule && !_deck.ClickThrough
        && !_app.WindowDrags.Active && InHoverGap(CursorInStage());

    internal void TrackHoverGap(Point? screen)
    {
        if (_item is null || _leaving || !IsVisible || _hit.IsMouseOver || _shape?.Style != CompactStyle.Capsule) return;
        if (screen is { } cursor && InHoverGap(_stage.PointFromScreen(cursor))) PointerEntered();
        else if (_held || _arrivedUnderPointer) PointerLeft();
    }

    private void PointerEntered()
    {
        if (_item is null || _leaving || _held) return;
        Hold();
        // A notice that arrives under a resting pointer does not open the panel by itself: the pointer leaves and comes back, or clicks.
        RestHover();
    }

    // The pointer rests on the notice (not on one of its buttons): the panel opens after its delay.
    private void RestHover()
    {
        // With the panel set to open on a click (ClickToExpand), resting on the notice does not open it either; nor, with
        // NoticeHoverStays, resting on a notice that shows its buttons. An agent's approval or question shows its buttons
        // however the panel opens; resting on it opens the panel only after a delay long enough to reach them.
        if (_item is null || _leaving || _arrivedUnderPointer || Settings.ClickToExpand) return;
        if (_item.Kind == AttentionKind.Notice && NoticeActions.HoverStays(Settings.NoticeHoverStays, Form, _part is not null)) return;
        bool ask = _item.Kind == AttentionKind.Notice && AgentAsk(Notice) is not null && _buttons.Children.Count > 0;
        _hoverOpen.Interval = TimeSpan.FromMilliseconds(Math.Max(1, NoticeActions.HoverDelay(Settings.OpenDelay, ask)));
        _hoverOpen.Start();
    }

    private void PointerLeft()
    {
        _hoverOpen.Stop();
        _arrivedUnderPointer = false;
        Release();
    }

    // While the pointer is on it, the notice does not run out.
    private void Hold() { if (!_held) { _held = true; Center.Hold(_deck, true); } }
    private void Release() { if (_held) { _held = false; Center.Hold(_deck, false); } }

    private Point CursorInStage()
    {
        var (bounds, _, scale) = WindowsHost.MonitorScreen(_deck.HotkeyMonitor) ?? WindowsHost.PrimaryScreen();
        var cursor = WindowsHost.Cursor();
        var framed = _frame.FromScreen(new DipRect((cursor.X - bounds.Left) / scale, (cursor.Y - bounds.Top) / scale, 0, 0));
        return new Point(framed.X - _stageRect.X, framed.Y - _stageRect.Y);
    }

    // ----- Geometry -----

    // The window holds the island with room around it for the bubbles and the backlight, and covers the island exactly.
    private void Layout(bool preserveWidth = false)
    {
        _shape = _deck.Collapsed;
        _frame = _deck.Frame;
        var surface = _shape.Surface;
        var (bounds, _, scale) = WindowsHost.MonitorScreen(_deck.HotkeyMonitor) ?? WindowsHost.PrimaryScreen();
        double dpi = PresentationSource.FromVisual(this) is null ? scale : VisualTreeHelper.GetDpi(this).DpiScaleX;
        _look = NoticeLook.Current(dpi); _dpi = dpi;
        var island = OnPixels(new Rect(surface.X, surface.Y, Math.Max(1, surface.Width), Math.Max(1, surface.Height)), bounds, scale);
        _restMonitor = island;
        _k = Form switch { IslandForm.Capsule => Math.Max(1, surface.Height) / IslandLiquid.DesignHeight, IslandForm.Notch => Math.Max(.5, _shape.BottomRadius / CollapsedLimits.NotchCorner), _ => Math.Max(.5, _deck.Scale) };
        double side = Form == IslandForm.Line ? 40 : 28, below = Form == IslandForm.Line ? 32 : 26;
        var monitor = _deck.MonitorBoundsDip;
        var slotPart = PartOf(_item);
        bool rebound = UsesRebound(Played, slotPart is not null);
        _reboundUsed = rebound;
        // A rebound takes the whole island: the part the notice before took must not narrow what is measured (BuildContentCore).
        if (rebound) _part = null;
        _targetWidth = rebound ? MeasureTargetWidth(island, scale, monitor) : island.Width;
        bool withGlow = rebound && Played == NoticeEffect.ReboundGlow;
        double reboundSide = ReboundSidePad(withGlow);
        // Reserve room for the liquid before showing a rebound. A Flash can interrupt it at
        // any width, and resizing the layered window on the last spring frame stalls rendering.
        var stage = new Rect(island.X - side * _k, island.Y - 26 * _k, island.Width + 2 * side * _k, island.Height + (26 + below) * _k);
        if (rebound)
        {
            double startW = preserveWidth && _currentWidth > 0 ? _currentWidth : island.Width;
            double enterPeak = NoticeRebound.Enter(startW, _targetWidth, ReboundSpeed, _shape.Scale).Range().Most;
            double exitPeak = NoticeRebound.Return(_targetWidth, island.Width, 0, _shape.Scale).Range().Most;
            double peakW = Math.Max(Math.Max(startW, island.Width), Math.Max(enterPeak, exitPeak)) + 8;
            double cxMon = island.X + island.Width / 2;
            // Include the shadow and any width overshoot outside the resting liquid's bounds.
            double topPad = withGlow ? 26 * _k : (Form == IslandForm.Notch ? 0 : Math.Max(4, _look.ShadowBlur - _look.ShadowDepth + 4) * Math.Max(1, _k));
            double botPad = withGlow ? below * _k : Math.Max(4, _look.ShadowBlur + _look.ShadowDepth + 4) * Math.Max(1, _k);
            stage.Union(new Rect(cxMon - peakW / 2 - reboundSide, island.Y - topPad, peakW + 2 * reboundSide, island.Height + topPad + botPad));
        }
        stage = Outward(stage, scale);
        stage.Intersect(new Rect(0, 0, Math.Max(1, monitor.Width), Math.Max(1, monitor.Height)));
        if (stage.IsEmpty) stage = island;
        // A notice that follows another over the shown window keeps the window where it is, grown only when it needs more room:
        // moved and resized while shown, the window drew one frame of its new content where it stood before, to one side.
        if (preserveWidth && IsVisible && !_stageRect.IsEmpty && _stageRect.Width > 0) stage.Union(_stageRect);
        _stageRect = stage;
        _restIsland = new Rect(island.X - stage.X, island.Y - stage.Y, island.Width, island.Height);
        _cx = _restIsland.X + _restIsland.Width / 2;
        _currentWidth = rebound && preserveWidth && _currentWidth > 0 ? _currentWidth : _restIsland.Width;
        _drawnWidth = _currentWidth;
        _island = rebound ? ReboundRect(_currentWidth) : _restIsland;
        // The stage keeps the frame's size and is drawn through the frame's mapping, as the panel's Stage is.
        _stage.Width = stage.Width; _stage.Height = stage.Height;
        _stage.LayoutTransform = Turn(_frame.Matrix);
        // Where the frame mirrors the island (the bottom and the left edges), the words and the buttons are mirrored back.
        bool mirrored = Mirrors(_frame);
        var upright = mirrored ? FlipY : Transform.Identity;
        _content.RenderTransform = upright; _buttons.RenderTransform = upright;
        Place(bounds, scale);
        // Liquid uses the same cached caps and light as the spring, including on
        // handoff. This avoids full-width software blur surfaces on every display.
        _keepBackdrop = !rebound && slotPart is null && Form != IslandForm.Line
            && (preserveWidth || MotionAllowed && Played is (NoticeEffect.Liquid or NoticeEffect.LiquidOnly));
        SetLiquidLayersActive(!rebound);
        if (!rebound)
            foreach (var layer in Layers) { layer.Width = stage.Width; layer.Height = stage.Height; }
        _part = !rebound && PartOf(_item) is { } part ? new Rect(part.X - stage.X, part.Y - stage.Y, part.Width, part.Height) : null;
        if (rebound || _keepBackdrop)
        {
            _reboundBackdrop.Width = stage.Width;
            _reboundBackdrop.Height = stage.Height;
            _reboundBackdrop.Visibility = Visibility.Visible;
            _reboundShadowOpacity = _deck.IslandCovered ? 1 : 0;
        }
        if (rebound)
        {
            double tx = _cx - _targetWidth / 2;
            var hit = new Rect(tx, _restIsland.Y, _targetWidth, _restIsland.Height);
            Canvas.SetLeft(_hit, hit.X); Canvas.SetTop(_hit, hit.Y); _hit.Width = hit.Width; _hit.Height = hit.Height;
            _buttons.Width = hit.Width; _buttons.Height = hit.Height; _buttons.Clip = null;
            AttachContentHost(true);
            _content.Clip = null;
            _content.Width = _targetWidth; _content.Height = _restIsland.Height;
            // Fixed centred slot directly on _stage: never re-arranged while width animates.
            Canvas.SetLeft(_reboundContentSlot, tx);
            Canvas.SetTop(_reboundContentSlot, _restIsland.Y);
            _reboundContentSlot.Width = _targetWidth;
            _reboundContentSlot.Height = _restIsland.Height;
            _reboundContentSlot.Visibility = Visibility.Visible;
            _shadow.Shown = 0;
            UpdateReboundClips(_currentWidth);
        }
        else
        {
            ClearReboundMotion();
            // The rebound leaves its buttons out of the pointer's reach while they fade (StartReboundEnter, StartExitRebound).
            _buttons.IsHitTestVisible = true;
            if (!_keepBackdrop)
            {
                _reboundBackdrop.Visibility = Visibility.Collapsed;
                _reboundBackdrop.ClearVisuals();
            }
            _reboundContentSlot.Visibility = Visibility.Collapsed;
            _reboundContentSlot.Clip = null;
            AttachContentHost(false);
            _shadow.Shown = _keepBackdrop ? 0 : 1;
            // The pointer's area: the island (a part's place), and for the thin indicator the band round it the island's own hover area takes.
            var hit = _part ?? (Form == IslandForm.Line ? new Rect(_island.X - 12, 0, _island.Width + 24, _island.Bottom + 10) : _island);
            Canvas.SetLeft(_hit, hit.X); Canvas.SetTop(_hit, hit.Y); _hit.Width = hit.Width; _hit.Height = hit.Height;
            _buttons.Width = double.NaN; _buttons.Height = double.NaN; _buttons.Clip = null;
            // The content lies over the whole island and is clipped to its outline, and in a part's place to the part as well.
            Canvas.SetLeft(_content, _island.X); Canvas.SetTop(_content, _island.Y); _content.Width = _island.Width; _content.Height = _island.Height;
            var outline = IslandBorder.BuildOutline(_island.Width, _island.Height, _shape.Shoulder, new CornerRadius(_shape.TopRadius, _shape.TopRadius, _shape.BottomRadius, _shape.BottomRadius));
            var clip = _part is { } area ? StreamedGeometry.From(Geometry.Combine(outline, new RectangleGeometry(new Rect(area.X - _island.X, area.Y - _island.Y, area.Width, area.Height)), GeometryCombineMode.Intersect, null)) : outline;
            // The clip lies under the content's own mirroring, so it is mirrored as well to keep the island's outline.
            if (mirrored) { clip = clip.Clone(); clip.Transform = new ScaleTransform(1, -1, 0, _island.Height / 2); }
            _content.Clip = clip;
        }
        _still = null; _rest = null; _restRim = null; _sampled = null; _edgeBrushes = null; _rimBrush = null; _gradient = null;
    }

    // The island on the device pixels the island underneath is drawn on. Its edges in DIPs fall between pixels at a display scale
    // above 100 percent, and the island underneath is laid out on whole pixels: drawn at those DIPs, the notice's island stood
    // half a pixel off it, and its words, placed by layout rounding from the same fraction, a pixel below its midline. The island
    // underneath is taken as drawn while it is at rest where the shape puts it; moving, or not yet shown, the surface's edges are
    // rounded to the nearest pixels instead.
    private Rect OnPixels(Rect island, Rect bounds, double scale)
    {
        if (_deck.Island is { } drawn && scale > 0 && PresentationSource.FromVisual(drawn) is not null && drawn.ActualWidth > 0 && drawn.ActualHeight > 0)
        {
            var pixels = new Rect(drawn.PointToScreen(new Point(0, 0)), drawn.PointToScreen(new Point(drawn.ActualWidth, drawn.ActualHeight)));
            var framed = _frame.FromScreen(new DipRect((pixels.X - bounds.Left) / scale, (pixels.Y - bounds.Top) / scale, pixels.Width / scale, pixels.Height / scale));
            var shown = new Rect(framed.X, framed.Y, framed.Width, framed.Height);
            double near = 1.5 / scale;
            if (Math.Abs(shown.X - island.X) <= near && Math.Abs(shown.Y - island.Y) <= near && Math.Abs(shown.Right - island.Right) <= near && Math.Abs(shown.Bottom - island.Bottom) <= near)
                return shown;
        }
        return Outward(island, scale, nearest: true);
    }

    // A rectangle's edges on whole device pixels: moved outwards, or to the nearest pixels.
    private static Rect Outward(Rect r, double scale, bool nearest = false)
    {
        if (!(scale > 0) || r.IsEmpty) return r;
        double Down(double v) => (nearest ? Math.Round(v * scale, MidpointRounding.AwayFromZero) : Math.Floor(v * scale + 1e-6)) / scale;
        double Up(double v) => (nearest ? Math.Round(v * scale, MidpointRounding.AwayFromZero) : Math.Ceiling(v * scale - 1e-6)) / scale;
        double left = Down(r.Left), top = Down(r.Top), right = Math.Max(left + 1 / scale, Up(r.Right)), bottom = Math.Max(top + 1 / scale, Up(r.Bottom));
        return new Rect(left, top, right - left, bottom - top);
    }

    // The frame's linear mapping as a transform, as MainWindow.Turn makes it; and whether it mirrors (the bottom and the left edges).
    private static Transform Turn((double M11, double M12, double M21, double M22) m)
    {
        if (m == (1, 0, 0, 1)) return Transform.Identity;
        var transform = new MatrixTransform(new Matrix(m.M11, m.M12, m.M21, m.M22, 0, 0));
        transform.Freeze();
        return transform;
    }
    private static bool Mirrors(EdgeFrame frame) { var m = frame.Matrix; return m.M11 * m.M22 - m.M12 * m.M21 < 0; }
    // Upside down within the element's own box (RenderTransformOrigin is its centre).
    private static readonly Transform FlipY = Freeze(new ScaleTransform(1, -1));

    // The stage's place on the screen is the frame's stage rectangle turned onto the edge.
    private void Place()
    {
        var (bounds, _, scale) = WindowsHost.MonitorScreen(_deck.HotkeyMonitor) ?? WindowsHost.PrimaryScreen();
        Place(bounds, scale);
    }
    private void Place(Rect bounds, double scale)
    {
        var onScreen = _frame.ToScreen(new DipRect(_stageRect.X, _stageRect.Y, _stageRect.Width, _stageRect.Height));
        if (!(Math.Abs(Width - onScreen.Width) <= 1e-4)) Width = onScreen.Width;
        if (!(Math.Abs(Height - onScreen.Height) <= 1e-4)) Height = onScreen.Height;
        int x = (int)Math.Round(bounds.Left + onScreen.X * scale), y = (int)Math.Round(bounds.Top + onScreen.Y * scale);
        if (PresentationSource.FromVisual(this) is not null && VisualTreeHelper.GetDpi(this).DpiScaleX is var current && Math.Abs(current - scale) > .001)
            WindowsHost.MoveTo(this, x, y);
        double dpi = PresentationSource.FromVisual(this) is null ? scale : VisualTreeHelper.GetDpi(this).DpiScaleX;
        double left = x / dpi, top = y / dpi;
        if (!(Math.Abs(Left - left) <= 1e-4)) Left = left;
        if (!(Math.Abs(Top - top) <= 1e-4)) Top = top;
    }

    private bool _liquidLayersActive = true, _keepBackdrop;
    private void SetLiquidLayersActive(bool active)
    {
        _liquidLayersActive = active;
        foreach (var layer in Layers)
        {
            bool moving = layer == _parts || layer == _edge || layer == _beads;
            layer.Element.Visibility = active && (!_keepBackdrop || moving) ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private (int ThemeGen, double Dpi, double SurfOp, double RimOp, double ContentOp, TextRenderingMode Smoothing, bool HighContrast)? _dressKey;

    private void Dress()
    {
        double dpi = PresentationSource.FromVisual(this) is null ? (WindowsHost.MonitorScreen(_deck.HotkeyMonitor) ?? WindowsHost.PrimaryScreen()).Scale : VisualTreeHelper.GetDpi(this).DpiScaleX;
        var smoothing = _deck.Island is { } island ? TextOptions.GetTextRenderingMode(island) : TextRenderingMode.Auto;
        double surfOp = _deck.Island is { } shown ? Math.Clamp(shown.SurfaceOpacity, IslandBorder.LeastSurface, 1) : 1;
        double rimOp = _deck.Island is { } edged ? Math.Clamp(edged.RimOpacity, 0, 1) : 1;
        double content = _deck.CompactContentOpacity;
        var key = (PanelTheme.Generation, dpi, surfOp, rimOp, content, smoothing, SystemParameters.HighContrast);
        bool lookChanged = _dressKey != key;
        if (lookChanged)
        {
            _dressKey = key;
            _look = NoticeLook.Current(dpi); _dpi = dpi; _sliceDpi = dpi;
            if (smoothing == TextRenderingMode.Auto) _stage.ClearValue(TextOptions.TextRenderingModeProperty);
            else TextOptions.SetTextRenderingMode(_stage, smoothing);
            _fill = null; _rim = null; _rimPen = null; _shadePen = null; _edgeBrushes = null; _edgeMask = null; _rimBrush = null; _gradient = null;
            _edgeLight = null;
            _surfaceOpacity = surfOp;
            _rimOpacity = rimOp;
            _contentLayer.Opacity = content; _reboundContentSlot.Opacity = content; _hit.Opacity = content;
        }
        if (_shape is not null && (_reboundUsed || _keepBackdrop))
        {
            DressReboundVisuals();
            RedrawReboundBackdrop(force: true);
            if (_keepBackdrop)
            {
                _edge.Fit(dpi, _stageRect.Width, _stageRect.Height);
                Paint();
            }
            return;
        }
        if (_shape is null) return;
        DressEffects();
        foreach (var layer in Layers) layer.Fit(dpi, _stageRect.Width, _stageRect.Height);
        Redraw();
    }

    // Assigning an Effect again replaces its rendering resource, including when the next notice uses the same material and scale.
    private (NoticeLook Look, double Scale, bool Line, bool SeeThrough)? _layerEffects;
    private void DressEffects()
    {
        bool line = _shape is not null && Form == IslandForm.Line;
        var key = (_look, _k, line, SeeThrough);
        if (_layerEffects == key) return;
        _layerEffects = key;
        // The island's shadow, from a copy of its body behind it; a see-through surface would show that copy, so it has none.
        _shadow.Effect = _look.ShadowOpacity <= 0 || _look.HighContrast || SeeThrough ? null : new DropShadowEffect
        {
            Color = _look.Shadow, BlurRadius = Math.Max(0, _look.ShadowBlur), ShadowDepth = _look.ShadowDepth, Direction = 270,
            Opacity = _look.ShadowOpacity, RenderingBias = RenderingBias.Performance
        };
        // The backlight's wide layer and the indicator's bloom are the prototype's blurred copies (σ 3.2; 1.6, 4 and 9), as kernel radii of 3σ.
        _glowWide.Effect = new BlurEffect { Radius = 3.2 * 3 * _k, RenderingBias = RenderingBias.Performance };
        // The shade under the backlight is softer (σ 5.5; the indicator's, under its bloom, 7).
        _shade.Effect = new BlurEffect { Radius = (line ? 7 : 5.5) * 3 * _k, RenderingBias = RenderingBias.Performance };
        _bloomSmall.Effect = new BlurEffect { Radius = 1.6 * 3 * _k, RenderingBias = RenderingBias.Performance };
        _bloomMiddle.Effect = new BlurEffect { Radius = 4 * 3 * _k, RenderingBias = RenderingBias.Performance };
        _bloomWide.Effect = new BlurEffect { Radius = 9 * 3 * _k, RenderingBias = RenderingBias.Performance };
    }

    // For pictures of the window taken off screen at a scale of their own (scripts/readme-media): the kept layers are made at
    // that scale, as they are at the display's when the window shows.
    internal void KeepAt(double scale)
    {
        double nextDpi = scale * MainWindow.SystemScale;
        if (Math.Abs(_sliceDpi - nextDpi) > 1e-4) { _sliceDpi = nextDpi; ClearReboundSlices(); if (_reboundUsed || _keepBackdrop) { DressReboundVisuals(); RedrawReboundBackdrop(force: true); } }
        if (!_reboundUsed) foreach (var layer in Layers) layer.Fit(nextDpi, _stageRect.Width, _stageRect.Height);
    }

    // Everything is drawn again: the island, its theme or the display's scale changed.
    private void Redraw()
    {
        if (_reboundUsed) { RedrawReboundBackdrop(force: true); return; }
        foreach (var layer in Layers) layer.InvalidateVisual();
        Paint();
    }

    // The light's color changed: what is drawn in it is drawn again.
    private void Relight()
    {
        _edgeBrushes = null;
        _edgeLight = null;
        // Shade and body do not depend on backlight color; only invalidate glow and edge slices.
        _sliceGlowKey = null;
        _sliceGlow = null;
        _sliceEdge = null;
        if (!_reboundUsed)
            foreach (var layer in new[] { _glowWide, _glowCore, _bloomWide, _bloomMiddle, _bloomSmall, _edge }) layer.InvalidateVisual();
    }

    // ----- Motion -----

    // With animations on and outside high contrast; without, the island keeps still and only shows the words.
    private bool MotionAllowed => Soft.Enabled && !_look.HighContrast;

    // What the shown item plays on this island (NoticeLevels.Effect): a notice that shows beyond the rate limit plays as a plain one.
    private NoticeEffect Played => _item is { } item
        ? NoticeLevels.Effect(item.Level, item.Subdued, Form, item.Style?.Liquid, item.Style?.Light ?? true, item.Style?.EffectiveMotion)
        : NoticeEffect.Still;

    // The backlight's color: the one chosen for levels 2 and 3 (white, the application's or a swatch), white for level 1.
    private Color Light()
    {
        if (_item is not { Level: NoticeLevel.Glow or NoticeLevel.Persistent }) return GlowColor;
        // For level 3 the notice's own (its sender's color, or the one of a warning, an error or a success) comes before the
        // level's style, unless the application has its own looks.
        if (_item.Level == NoticeLevel.Persistent && !OwnLooks(_item) && Notice is { } own && NoticeTones.Glow(own) is { } tone && ColorConverter.ConvertFromString(tone) is Color toned) return toned;
        // BrimDeck's own notices that name a backlight (the weather's alerts) keep it at level 2 too.
        if (_item.Level == NoticeLevel.Glow && !OwnLooks(_item) && Notice is { Origin: NoticeOrigin.Internal, Glow: { Length: > 0 } glow } && ColorConverter.ConvertFromString(glow) is Color lit) return lit;
        if (_item is not { Style.Color: { Length: > 0 } chosen }) return GlowColor;
        if (chosen == NoticeStyle.AppColor)
            return Notice is { } notice ? _look.AppColor(Center.Icons.AccentFor(notice, Settings.NoticeRule(notice.AppKey))) : GlowColor;
        return ColorConverter.ConvertFromString(chosen) is Color color ? color : GlowColor;
    }

    private Rect BaseRect => _reboundUsed ? _restIsland : _island;

    private (IslandForm Form, double Width, double Height, double Corner, double Shoulder) _movingKey;
    private IslandLiquid? _movingModel;
    private IslandLiquid MovingModel()
    {
        var box = BaseRect;
        var key = (Form, box.Width / _k, box.Height / _k, _shape.BottomRadius / _k, _shape.Shoulder / _k);
        if (_movingModel is not null && _movingKey == key) return _movingModel;
        _movingKey = key;
        return _movingModel = Model(true);
    }

    private IslandLiquid Model(bool liquid, double? widthOverride = null)
    {
        var form = Form;
        var box = widthOverride is null ? BaseRect : _island;
        double width = (widthOverride ?? box.Width) / _k, height = box.Height / _k;
        return form switch
        {
            IslandForm.Notch => new IslandLiquid(form, width, height, liquid: liquid, fury: Fury, corner: _shape.BottomRadius / _k, shoulder: _shape.Shoulder / _k),
            _ => new IslandLiquid(form, width, height, liquid: liquid, fury: Fury)
        };
    }

    private IslandLiquid Still => _still ??= Model(liquid: false);

    // A short rest after a notice's motion before the next notice may take the island with its own.
    private const double Rest = .25;

    // replay: a staying notice plays again (_replay); one shown with the rebound then shakes in its place (ReplayRebound).
    private void StartMotion(bool replay = false)
    {
        if (replay && _reboundUsed && _reboundPhase != ReboundPhase.Exit && Played is var again && again == _effect
            && UsesRebound(again, _part is not null)) { ReplayRebound(); return; }
        StopMotion(resetRebound: false);
        _awaitingStart = false;
        _replay.Stop();
        var effect = Played;
        if (!MotionAllowed || effect == NoticeEffect.Still) { Paint(); return; }
        _effect = effect;
        var light = Light();
        if (light != _light) { _light = light; Relight(); }
        else if (_edgeMoved) _edge.InvalidateVisual();

        if (UsesRebound(effect, _part is not null))
        {
            _liquid = null;
            _reboundUsed = true;
            double lit = effect == NoticeEffect.ReboundGlow ? NoticeRebound.GlowDelay + IslandLiquid.GlowLength : 0;
            _length = Math.Max(NoticeRebound.EnterSeconds, lit);
            StartReboundEnter();
            if (_item is { Persistent: true }) { _replay.Interval = AttentionCoordinator.PersistentReplay; _replay.Start(); }
            if (_item is { IsNotice: true }) Center.Playing(_deck, TimeSpan.FromSeconds(_length / Pace + Rest));
            return;
        }

        // Without the liquid the model keeps the island's shape and only times the backlight (the indicator: its breathing).
        bool liquid = effect is NoticeEffect.Liquid or NoticeEffect.LiquidOnly;
        _liquid = liquid ? MovingModel() : Still;
        // The frames end once the shape is at rest again and the light has faded: the model's whole length (Total) leaves a
        // fifth of a second after the last ripple in which every frame would draw nothing.
        double litLen = effect == NoticeEffect.LiquidOnly ? 0 : NoticeLevels.EffectLength(effect == NoticeEffect.Brighten ? effect : NoticeEffect.Glow, Form);
        _length = (liquid ? Math.Max(_liquid.Settled, litLen) : litLen) + .05;
        // The other monitors may still be switching layers. Time the effect from its first frame.
        _start = double.NaN; _t = 0;
        NoticeFrameClock.Start(_parts, Step);
        if (_item is { Persistent: true }) { _replay.Interval = AttentionCoordinator.PersistentReplay; _replay.Start(); }
        // Another notice waits for this one's motion to have played (AttentionCoordinator.Playing).
        if (_item is { IsNotice: true }) Center.Playing(_deck, TimeSpan.FromSeconds(_length / Pace + Rest));
    }

    internal const int FrameLimit = 120;
    internal static void LimitFrames(Timeline animation)
    {
        if (Motion.FrameRate > FrameLimit) Timeline.SetDesiredFrameRate(animation, FrameLimit);
    }

    // One display frame of the motion; false once it has played.
    private bool Step(double now)
    {
        if (_liquid is null) return false;
        if (double.IsNaN(_start)) _start = Math.Min(now, Eased.Now);
        _t = Math.Max(0, now - _start) * Pace;
        if (_t >= _length) { StopMotion(resetRebound: false); return false; }
        Paint();
        return true;
    }

    private void StopMotion(bool resetRebound = true, bool keepReturn = false)
    {
        _awaitingStart = false;
        ClearReboundMotion();
        bool hadLiquid = _liquid is not null;
        _liquid = null;
        _reboundPhase = ReboundPhase.None;
        if (resetRebound)
        {
            _reboundUsed = false;
            _currentWidth = _restIsland.Width;
            _drawnWidth = _restIsland.Width;
            if (_restIsland.Width > 0) _island = _restIsland;
            if ((keepReturn || _keepBackdrop) && _restIsland.Width > 0)
            {
                _reboundBackdrop.Visibility = Visibility.Visible;
                RedrawReboundBackdrop(force: true);
                StopFades(_returnImage);
                if (_returnImage.Source is not null)
                {
                    _returnImage.Opacity = 1;
                    _returnImage.Visibility = Visibility.Visible;
                }
            }
            else
            {
                ClearReturnSnapshot();
                _reboundBackdrop.Visibility = Visibility.Collapsed;
                _reboundContentSlot.Visibility = Visibility.Collapsed;
                _reboundContentSlot.Clip = null;
                AttachContentHost(false);
                if (_item is not null && _liquidLayersActive && _shape is not null && _stageRect.Width > 0)
                {
                    _shadow.Shown = 1;
                    _body.DrawNow();
                    if (_shadow.Effect is not null) _shadow.DrawNow();
                }
            }
        }
        else
        {
            // Keep the return snapshot if fading out for an interrupting notice; only clear the glow opacities.
            if (_reboundBackdrop.Visibility == Visibility.Visible) RedrawReboundBackdrop();
        }
        if (_liquidLayersActive)
            foreach (var layer in new[] { _shadow, _shade, _glowWide, _glowCore, _edge }) layer.SetCacheAllowed(true);
        if (hadLiquid) Paint();
    }

    // How strong the shade is at its darkest, under the backlight and under the indicator's bloom.
    private const double ShadeMost = .55, LineShadeMost = .65;

    // One frame: how strongly each kept layer shows at this moment, and a new drawing of what the liquid moves. The shade rises
    // and falls with the light, and is as strong as the light is bright, since a white light is lost on a light desktop while a
    // deep color shows there by itself and would only be dulled. Nothing of the light shows on a notice in a part's place.
    private void Paint()
    {
        if (_shape is null || _reboundUsed) return;
        // The liquid alone (NoticeEffect.LiquidOnly) plays without any of the light.
        bool line = Form == IslandForm.Line, playing = _liquid is not null && _part is null, lit = playing && _effect != NoticeEffect.LiquidOnly;
        double glow = lit && !line ? IslandLiquid.GlowAt(_t) : 0;
        double breath = lit && line && _effect != NoticeEffect.Brighten ? IslandLiquid.BreathAt(_t) : 0;
        double shade = (line ? breath * LineShadeMost : glow * ShadeMost) * new ThemeColor(255, _light.R, _light.G, _light.B).Luminance;
        if (_keepBackdrop)
        {
            if (glow > 0) EnsureReboundGlowSlices();
            _glowOp = glow;
            _shadeOp = shade;
            // The liquid's edge follows the moving outline, not the backdrop.
            _edgeOp = 0;
            RedrawReboundBackdrop();
        }
        else
        {
            _glowWide.Shown = _glowCore.Shown = glow;
            _shade.Shown = shade;
        }
        bool overlay = PaintOverlay(glow);
        if (!overlay && _drawingOverlay)
        {
            _drawingOverlay = false;
            _parts.DrawNow();
        }
        bool edgeLiquid = _liquid is { Liquid: true };
        // Disable offscreen BitmapCache on _edge during liquid motion so it is not re-rasterized to a GPU texture every frame.
        _edge.SetCacheAllowed(!edgeLiquid);
        _edge.Shown = !overlay && glow > 0 ? glow * EdgeLight().Strength : 0;
        // The light along the edge follows the liquid while it shows. What a frame draws is drawn at once (Layer.DrawNow), not
        // left to the next layout pass.
        if (!overlay && glow > 0 && edgeLiquid) _edge.DrawNow();
        _bloomWide.Shown = breath * .55; _bloomMiddle.Shown = breath * .6; _bloomSmall.Shown = breath * .8;
        if (overlay) return;
        if (line) PaintLine();
        else if (_liquid is { Liquid: true } || _partsDrawn) { _parts.DrawNow(); _beads.DrawNow(); }
    }

    // The indicator is drawn again only when it changes: every frame while the liquid moves it, else when its color does.
    // What it was last drawn as (DrawLine).
    private (bool Moving, Color Color)? _lineDrawn;

    private void PaintLine()
    {
        bool moving = _liquid is { Liquid: true };
        if (!moving && _lineDrawn == (moving, LineColor())) return;
        _body.DrawNow();
    }

    // ----- Drawing -----

    private Brush? _fill, _rim, _gradient, _rimBrush;

    private Brush Fill => _fill ??= Freeze(new SolidColorBrush(_look.Surface));
    // How opaque the island's material is drawn: the island's own (MainWindow.ApplySurface, DeckSettings.CompactSurfaceTransparency),
    // so the notice is as see-through as the island it covers. The rim takes the island's rim opacity, the content the island's
    // content opacity; the light keeps its strength.
    private double _surfaceOpacity = 1, _rimOpacity = 1;
    // Whether the desktop shows through the material: a see-through setting or a theme whose surface color is.
    private bool SeeThrough => _look.Surface.A < 255 || _surfaceOpacity < 1;
    // Draws the material (the base color and the theme's layers) as see-through as the island's surface.
    private void PushMaterial(DrawingContext drawing) { if (_surfaceOpacity < 1) drawing.PushOpacity(_surfaceOpacity); }
    private void PopMaterial(DrawingContext drawing) { if (_surfaceOpacity < 1) drawing.Pop(); }
    private Brush Rim => _rim ??= Freeze(RimAt(_look.Rim.Clone(), _rimOpacity));
    private static Brush RimAt(Brush rim, double opacity) { rim.Opacity *= opacity; return rim; }

    // The island at rest, kept until the island changes.
    private Geometry? _rest;

    // The outline at the frame being drawn: how far each of its points stands out, and the points a drawing needs. On a straight
    // edge those are few: a chord between two of them stays within Fine of the points it skips, so an edge at rest takes a point
    // every Span and a long swell one in about eight; every point of a curve is kept. Made once for the layers that draw it.
    private double[] _outs = [];
    private readonly List<int> _kept = [];
    // The kept points in the stage: where each lies at rest, its outward normal as long as one DIP of the design, and how far it
    // stands out. The drawings of a frame move each point along its normal from these, without asking the model again.
    private Point[] _at = [];
    private Vector[] _normal = [];
    private double[] _out = [];
    // The points of one figure of a frame's drawing, filled and handed over whole (PolyLineTo).
    private readonly List<Point> _run = [];
    private (IslandLiquid Model, double Time)? _sampled;
    private const double Fine = .05;
    private const int Span = 24;

    private IslandLiquid Sample()
    {
        var moving = _liquid is { Liquid: true } ? _liquid : null;
        var model = moving ?? Still;
        double time = moving is null ? 0 : _t;
        if (_sampled is { } made && ReferenceEquals(made.Model, model) && made.Time == time) return model;
        var outline = model.OutlinePoints;
        int count = outline.Length;
        if (_outs.Length < count) _outs = new double[count];
        if (moving is null) Array.Clear(_outs, 0, count); else moving.EdgeOuts(time, _outs);
        _kept.Clear();
        for (int a = 0; a < count;)
        {
            _kept.Add(a);
            if (a == count - 1) break;
            int b = a + 1;
            ref readonly var at = ref outline[a];
            // At rest so far: every point from a to b lies on the outline, as most of a long island does at any moment. The next
            // one that does too needs no look at those between.
            bool rest = _outs[a] == 0 && _outs[b] == 0;
            for (; b < count - 1 && b - a < Span; b++)
            {
                ref readonly var next = ref outline[b + 1];
                if (next.Nx != at.Nx || next.Ny != at.Ny) break;
                if (rest && _outs[b + 1] == 0) continue;
                rest = false;
                double step = (_outs[b + 1] - _outs[a]) / (b + 1 - a);
                bool fits = true;
                for (int j = a + 1; j <= b && fits; j++) fits = Math.Abs(_outs[j] - _outs[a] - step * (j - a)) <= Fine;
                if (!fits) break;
            }
            a = b;
        }
        int kept = _kept.Count;
        if (_at.Length < kept) { _at = new Point[kept]; _normal = new Vector[kept]; _out = new double[kept]; }
        for (int k = 0; k < kept; k++)
        {
            ref readonly var p = ref outline[_kept[k]];
            _at[k] = new Point(_island.X + p.X * _k, _island.Y + p.Y * _k);
            _normal[k] = new Vector(p.Nx * _k, p.Ny * _k);
            _out[k] = _outs[_kept[k]];
        }
        _sampled = (model, time);
        return model;
    }

    // The k-th kept point moved off along its normal, in the stage: by off from where it lies at rest (At), or by off more than
    // it stands out at this frame (Off).
    private Point At(int k, double off) => _at[k] + _normal[k] * off;
    private Point Off(int k, double off) => _at[k] + _normal[k] * (_out[k] + off);

    // The k-th kept point as it stands at this frame, moved in by depth (the stage's DIPs) across the edge as it runs there,
    // between its neighbours within from..to. A band between the edge and these points is as wide on a ripple's slope as on
    // level edge, as a line drawn with a pen is; moved along the normals at rest it would thin out on the slopes.
    private Point Inside(int k, int from, int to, double depth)
    {
        var point = Off(k, 0);
        var along = Off(Math.Min(to, k + 1), 0) - Off(Math.Max(from, k - 1), 0);
        var across = new Vector(along.Y, -along.X);
        double length = across.Length;
        if (!(length > 1e-9)) return point - _normal[k] / _k * depth;
        across /= length;
        return across * _normal[k] < 0 ? point + across * depth : point - across * depth;
    }

    // The island at rest, kept until the island changes.
    private Geometry RestOutline()
    {
        if (_rest is not null) return _rest;
        var box = BaseRect;
        if (Form == IslandForm.Line)
        {
            double r = box.Height / 2;
            return _rest = Freeze(new RectangleGeometry(box, r, r));
        }
        var outline = IslandBorder.BuildOutline(box.Width, box.Height, _shape.Shoulder, new CornerRadius(_shape.TopRadius, _shape.TopRadius, _shape.BottomRadius, _shape.BottomRadius)).Clone();
        outline.Transform = new TranslateTransform(box.X, box.Y);
        return _rest = Freeze(outline);
    }

    private Pen? _rimPen, _shadePen;

    private Pen RimPen() => _rimPen ??= Freeze(new Pen(Rim, _look.RimWidth * 2) { LineJoin = PenLineJoin.Round });
    private Pen ShadePen() => _shadePen ??= Freeze(new Pen(Brushes.Black, 4 * _k) { LineJoin = PenLineJoin.Round });

    // The line the rim is drawn along: the outline at rest, without its top edge where that lies against the screen's edge (the
    // notch), as the island leaves it out (IslandBorder.IsTopDocked).
    private Geometry? _restRim;
    private Geometry RestRim()
    {
        if (_restRim is not null) return _restRim;
        var corners = new CornerRadius(_shape.TopRadius, _shape.TopRadius, _shape.BottomRadius, _shape.BottomRadius);
        var box = BaseRect;
        if (Form == IslandForm.Line || !IslandBorder.IsTopDocked(_shape.Shoulder, corners)) return _restRim = RestOutline();
        var rim = IslandBorder.BuildOutline(box.Width, box.Height, _shape.Shoulder, corners, openTop: true).Clone();
        rim.Transform = new TranslateTransform(box.X, box.Y);
        return _restRim = Freeze(rim);
    }

    // The island's shadow, from a copy of the island at rest: the few DIPs the liquid stands out do not show in it.
    private void DrawShadow(DrawingContext drawing)
    {
        if (_reboundUsed || _shadow.Effect is null || Form == IslandForm.Line || _part is not null) return;
        drawing.DrawGeometry(Fill, null, RestOutline());
    }

    // The island at rest. What the liquid pushes out of it is drawn over its edge (DrawParts), so it is not drawn again while
    // the liquid moves; the indicator's thread is (DrawLine).
    private void DrawBody(DrawingContext drawing)
    {
        if (_reboundUsed) return;
        if (Form == IslandForm.Line) { DrawLine(drawing); return; }
        var body = RestOutline();
        // In a part's place only that part of the island is drawn, over the part the island shows there.
        if (_part is { } part) drawing.PushClip(new RectangleGeometry(part));
        PushMaterial(drawing);
        drawing.DrawGeometry(Fill, null, body);
        if (_look.Gradient is { } gradient) drawing.DrawGeometry(gradient, null, body);
        if (_look.Pattern is { } pattern) drawing.DrawGeometry(pattern, null, body);
        PopMaterial(drawing);
        if (_look.RimWidth > 0)
        {
            // Clipped to the body, the outer half of the stroke goes, so the pen is twice the rim's width (as IslandBorder's).
            drawing.PushClip(body);
            drawing.DrawGeometry(null, RimPen(), RestRim());
            drawing.Pop();
        }
        if (_part is not null) drawing.Pop();
    }

    // The shade behind the island, under the backlight: the island's own shape at rest, a little larger, in black, blurred by its
    // layer. On a light desktop the white backlight cannot be seen; there the shade is what shows, and the backlight reads as light
    // against it. On a dark desktop the shade is lost and the backlight shows as before. Drawn once; Shade sets how strong it is.
    private void DrawShade(DrawingContext drawing)
    {
        if (_reboundUsed || _part is not null) return;
        if (Form == IslandForm.Line)
        {
            // The indicator's: its shape grown by 4 and moved down by 3, under its bloom.
            double grow = 4 * _k, half = _island.Height / 2 + grow;
            drawing.DrawRoundedRectangle(Brushes.Black, null, new Rect(_island.X - grow, _island.Y - grow + 3 * _k, _island.Width + 2 * grow, 2 * half), half, half);
            return;
        }
        // Grown by 2: the fill, and a stroke of that width round it. The notch's is not carried on above the screen's edge, so it
        // thins out towards the shoulders as the backlight does.
        drawing.DrawGeometry(Brushes.Black, ShadePen(), RestOutline());
    }

    // The light along the island's edge, on its own surface: strongest where it begins (EdgeInset from the edge) and gone 6 DIPs
    // further in, EdgeMost · exp(−(d / 2.2)^1.3) at the distance d from there, as bands of growing depth whose strengths add up to that.
    private const double EdgeMost = .9;
    private static readonly (double Depth, double Alpha)[] EdgeSteps = MakeEdgeSteps();
    private Brush[]? _edgeBrushes;
    private Point[] _edgeLine = [];

    private static (double Depth, double Alpha)[] MakeEdgeSteps()
    {
        double[] depths = [6, 5, 4.1, 3.3, 2.6, 2, 1.5, 1, .6];
        var steps = new (double, double)[depths.Length];
        double outer = 0;
        for (int i = 0; i < depths.Length; i++)
        {
            double target = EdgeMost * Math.Exp(-Math.Pow(depths[i] / 2.2, 1.3));
            steps[i] = (depths[i], 1 - (1 - target) / (1 - outer));
            outer = target;
        }
        return steps;
    }

    // The light's color on the surface and how strong it is drawn. The backlight's white is the theme's own text color there, which
    // always stands out from the surface; on a light surface that is a dark line, drawn weaker so that it does not read as a border.
    // A chosen color (level 3) is drawn as the theme draws colors chosen outside it.
    private (Color Color, double Strength)? _edgeLight;
    private (Color Color, double Strength) EdgeLight() => _edgeLight ??= ResolveEdgeLight();

    private (Color Color, double Strength) ResolveEdgeLight()
    {
        if (_light != GlowColor) return (_look.AppColor(_light), 1);
        var text = ColorConverter.ConvertFromString(_look.Primary) is Color primary ? Color.FromRgb(primary.R, primary.G, primary.B) : GlowColor;
        bool darker = new ThemeColor(255, text.R, text.G, text.B).Luminance < new ThemeColor(255, _look.Surface.R, _look.Surface.G, _look.Surface.B).Luminance;
        return (text, darker ? .55 : 1);
    }

    // How far inside the island's edge its light begins. The strip left between them keeps the island's own color, so the light
    // has the island on both sides of it and shows as a line of light on any desktop; right at the edge, a white light met a
    // light desktop and only made the edge look soft.
    private const double EdgeInset = 1.25;

    // The light along the edge, flashing with the backlight (Paint). It is drawn on the island, which BrimDeck colors itself, so
    // it shows whatever the desktop behind is; under the content, which stays as it is. Each of EdgeSteps is a band from the
    // line EdgeInset inside the outline to its depth further in, filled; the notch's are left open at its top edge, which lies
    // against the screen. Without the liquid the outline is the island's at rest and the picture is kept; with it the light
    // follows the frame's outline and is drawn again while it shows (Paint), from the few points Sample keeps. (Strokes of the
    // whole outline clipped to its inside, as at first, cost a long island several milliseconds a frame.)
    private Brush? _edgeMask;
    private void DrawEdgeLight(DrawingContext drawing)
    {
        _edgeMoved = false;
        if (_reboundUsed || _part is not null || Form == IslandForm.Line) return;
        Sample();
        int count = _kept.Count;
        if (count < 3) return;
        _edgeMoved = _liquid is { Liquid: true };
        var (color, _) = EdgeLight();
        bool notch = Form == IslandForm.Notch;
        // Brightest over the middle and dimmer towards the ends, as the backlight.
        if (_edgeBrushes is null)
        {
            (double, double)[] stops = notch ? [(0, .6), (.06, .72), (.28, 1), (.72, 1), (.94, .72), (1, .6)] : [(0, .6), (.12, .78), (.32, 1), (.68, 1), (.88, .78), (1, .6)];
            _edgeBrushes = [.. EdgeSteps.Select(step => (Brush)Fade(_island.X, _island.Right, stops, color, step.Alpha))];
        }
        // The notch's fades out up its shoulders to nothing where they meet the screen.
        if (notch) drawing.PushOpacityMask(_edgeMask ??= Freeze(new LinearGradientBrush(Colors.Transparent, Colors.Black, new Point(0, _island.Y + _k), new Point(0, _island.Y + Math.Max(2 * _k, _shape.Shoulder * 7 / 16)))
            { MappingMode = BrushMappingMode.Absolute }));
        // The line the light begins at is the same for every band: its points are made once.
        if (_edgeLine.Length < count) _edgeLine = new Point[count];
        for (int k = 0; k < count; k++) _edgeLine[k] = Off(k, -EdgeInset);
        for (int step = 0; step < EdgeSteps.Length; step++)
        {
            double depth = EdgeInset + EdgeSteps[step].Depth;
            var band = new StreamGeometry { FillRule = FillRule.EvenOdd };
            using (var g = band.Open())
            {
                // The capsule's: the ring between two loops. The notch's: along the line and back along its depth.
                g.BeginFigure(_edgeLine[0], true, true);
                _run.Clear();
                for (int k = 1; k < count; k++) _run.Add(_edgeLine[k]);
                if (notch) for (int k = count - 1; k >= 0; k--) _run.Add(Off(k, -depth));
                g.PolyLineTo(_run, true, false);
                if (!notch)
                {
                    g.BeginFigure(Off(0, -depth), true, true);
                    _run.Clear();
                    for (int k = 1; k < count; k++) _run.Add(Off(k, -depth));
                    g.PolyLineTo(_run, true, false);
                }
            }
            band.Freeze();
            drawing.DrawGeometry(_edgeBrushes[step], null, band);
        }
        if (notch) drawing.Pop();
    }

    // A theme's gradient or rim spreads over the island's bounds; drawn on a part of the island alone it is given those bounds.
    private Brush OnIsland(Brush brush)
    {
        if (brush is not LinearGradientBrush { MappingMode: BrushMappingMode.RelativeToBoundingBox } relative) return brush;
        var absolute = relative.Clone();
        absolute.MappingMode = BrushMappingMode.Absolute;
        absolute.StartPoint = new Point(_island.X + relative.StartPoint.X * _island.Width, _island.Y + relative.StartPoint.Y * _island.Height);
        absolute.EndPoint = new Point(_island.X + relative.EndPoint.X * _island.Width, _island.Y + relative.EndPoint.Y * _island.Height);
        return Freeze(absolute);
    }

    // What the liquid moves at this frame, over the island at rest: each stretch of the outline that stands out, from just inside
    // the island's edge (so no seam shows, and the rim there is covered) out to where the ripples push it, in the island's
    // material with the rim along its new edge. Only those stretches are made, from the points Sample keeps, however long the
    // island is.
    private void DrawParts(DrawingContext drawing)
    {
        _partsDrawn = false;
        if (_drawingOverlay && _overlay is not null) { _overlay.Draw(drawing, _island); return; }
        if (_liquid is not { Liquid: true } || Form == IslandForm.Line || _part is not null) return;
        Sample();
        // A see-through surface drawn twice would show darker: there the stretch begins at the edge itself.
        double rim = _look.RimWidth, seam = SeeThrough ? 0 : Math.Max(1, rim + .5) / _k;
        const double Least = .04;
        StreamGeometry? swells = null, rims = null;
        StreamGeometryContext? g = null, r = null;
        int count = _kept.Count;
        for (int k = 0; k < count; k++)
        {
            if (!(_out[k] > Least)) continue;
            int from = Math.Max(0, k - 1);
            while (k < count && _out[k] > Least) k++;
            int to = Math.Min(count - 1, k);
            g ??= (swells = new StreamGeometry { FillRule = FillRule.Nonzero }).Open();
            g.BeginFigure(At(from, -seam), true, true);
            _run.Clear();
            for (int j = from; j <= to; j++) _run.Add(Off(j, 0));
            for (int j = to; j > from; j--) _run.Add(At(j, -seam));
            g.PolyLineTo(_run, true, false);
            if (!(rim > 0)) continue;
            // The rim along the new edge: the band from the edge to the rim's width inside it, filled. Drawn as a line with a
            // pen, as at first, it cost a frame more than anything else of the liquid: WPF widens a stroke on the processor.
            r ??= (rims = new StreamGeometry { FillRule = FillRule.Nonzero }).Open();
            r.BeginFigure(Off(from, 0), true, true);
            _run.Clear();
            for (int j = from + 1; j <= to; j++) _run.Add(Off(j, 0));
            for (int j = to; j >= from; j--) _run.Add(Inside(j, from, to, rim));
            r.PolyLineTo(_run, true, false);
        }
        g?.Close(); r?.Close();
        if (swells is not null)
        {
            swells.Freeze();
            PushMaterial(drawing);
            drawing.DrawGeometry(Fill, null, swells);
            if (_look.Gradient is { } gradient) drawing.DrawGeometry(_gradient ??= OnIsland(gradient), null, swells);
            if (_look.Pattern is { } pattern) drawing.DrawGeometry(pattern, null, swells);
            PopMaterial(drawing);
            if (rims is not null)
            {
                rims.Freeze();
                drawing.DrawGeometry(_rimBrush ??= OnIsland(Rim), null, rims);
            }
            _partsDrawn = true;
        }
    }

    // The beads that trail some ripples, in the island's own color, over the light along its edge.
    private void DrawBeads(DrawingContext drawing)
    {
        if (_drawingOverlay || _liquid is not { Liquid: true } liquid || Form == IslandForm.Line || _part is not null) return;
        liquid.Beads(_t, _circles);
        if (_circles.Count == 0) return;
        var beads = new StreamGeometry { FillRule = FillRule.Nonzero };
        using (var b = beads.Open())
            foreach (var c in _circles) Circle(b, _island.X + c.X * _k, _island.Y + c.Y * _k, c.R * _k);
        beads.Freeze();
        PushMaterial(drawing);
        drawing.DrawGeometry(Fill, null, beads);
        PopMaterial(drawing);
        _partsDrawn = true;
    }

    // How bright the indicator is at this frame: two breaths, or the one of a plain notice.
    private double LineLight => _effect switch { NoticeEffect.Brighten => IslandLiquid.FlashAt(_t), NoticeEffect.LiquidOnly => 0, _ => IslandLiquid.BreathAt(_t) };

    // The indicator's color at this frame: its own, brightened towards the light as it breathes.
    private Color LineColor()
    {
        var color = PanelTheme.ColorOf("indicator");
        if (_liquid is null) return color;
        double b = LineLight * .85;
        var flash = _light == GlowColor ? LineFlash : _light;
        return Color.FromArgb((byte)Math.Round(color.A + (flash.A - color.A) * b), (byte)Math.Round(color.R + (flash.R - color.R) * b),
            (byte)Math.Round(color.G + (flash.G - color.G) * b), (byte)Math.Round(color.B + (flash.B - color.B) * b));
    }

    // The indicator: its thread with round ends, the droplets leaving them, in the indicator's color brightening as it breathes.
    private void DrawLine(DrawingContext drawing)
    {
        var lit = LineColor();
        _lineDrawn = (_liquid is { Liquid: true }, lit);
        // Without the liquid the thread keeps its shape, the one it has at rest: only its color changes.
        if (_liquid is not { Liquid: true } liquid)
        {
            PushMaterial(drawing);
            drawing.DrawGeometry(Freeze(new SolidColorBrush(lit)), null, RestOutline());
            PopMaterial(drawing);
            return;
        }
        double cx = _island.X + _island.Width / 2, cy = _island.Y + _island.Height / 2, h0 = liquid.Height / 2;
        double left = -liquid.LineEnd(_t, -1) + h0, right = liquid.LineEnd(_t, 1) - h0;
        var geometry = new StreamGeometry { FillRule = FillRule.Nonzero };
        using (var g = geometry.Open())
        {
            int n = Math.Max(4, (int)Math.Ceiling((right - left) / .5));
            // Bottom left to right, then top right to left: the same turning as the circles, so where they overlap the fill adds up.
            g.BeginFigure(new Point(cx + left * _k, cy + liquid.LineHalf(left, _t) * _k), true, true);
            for (int i = 1; i <= n; i++) { double x = left + (right - left) * i / n; g.LineTo(new Point(cx + x * _k, cy + liquid.LineHalf(x, _t) * _k), true, false); }
            for (int i = n; i >= 0; i--) { double x = left + (right - left) * i / n; g.LineTo(new Point(cx + x * _k, cy - liquid.LineHalf(x, _t) * _k), true, false); }
            Circle(g, cx + left * _k, cy, liquid.LineHalf(left, _t) * _k);
            Circle(g, cx + right * _k, cy, liquid.LineHalf(right, _t) * _k);
            liquid.LineDrops(_t, _circles, _necks);
            foreach (var c in _circles) Circle(g, cx + c.X * _k, cy + c.Y * _k, c.R * _k);
            foreach (var neck in _necks) NeckFigure(g, neck, cx, cy);
        }
        geometry.Freeze();
        PushMaterial(drawing);
        drawing.DrawGeometry(Freeze(new SolidColorBrush(lit)), null, geometry);
        PopMaterial(drawing);
    }

    // The capsule's and the notch's backlight: behind the island, so the liquid shows dark against it. wide: the blurred outer
    // layer. Drawn once at its brightest; Paint sets how bright it shows.
    private void DrawGlow(DrawingContext drawing, bool wide)
    {
        if (_reboundUsed || Form == IslandForm.Line || _part is not null) return;
        var box = BaseRect;
        var model = Still;
        var band = new StreamGeometry { FillRule = FillRule.EvenOdd };
        LinearGradientBrush brush;
        if (Form == IslandForm.Capsule)
        {
            double cx = box.X + box.Width / 2, cy = box.Y + box.Height / 2;
            double left = -model.Width / 2, right = model.Width / 2;
            var (outer, inner) = model.CapsuleRing(left, right, wide ? 10 : 3.4);
            using (var c = band.Open()) { Polygon(c, outer, cx, cy); Polygon(c, inner, cx, cy); }
            brush = Fade(cx + left * _k, cx + right * _k, [(0, .6), (.12, .78), (.32, 1), (.68, 1), (.88, .78), (1, .6)]);
        }
        else
        {
            using (var c = band.Open()) Polygon(c, model.NotchBand(wide ? 12 : 3.8), box.X, box.Y);
            brush = Fade(box.X, box.Right, [(0, .6), (.06, .72), (.28, 1), (.72, 1), (.94, .72), (1, .6)]);
        }
        band.Freeze();
        drawing.DrawGeometry(brush, null, band);
    }

    // The indicator's bloom: its own shape at rest grown by grow and moved down by drop, blurred (the layer's effect). Paint
    // lets it breathe; a plain notice has none, the line alone lights up.
    private void DrawBloom(DrawingContext drawing, double grow, double drop)
    {
        if (Form != IslandForm.Line) return;
        double cx = _island.X + _island.Width / 2, cy = _island.Y + _island.Height / 2;
        double half = _island.Height / 2 + grow * _k, reach = _island.Width / 2 + grow * _k;
        drawing.DrawRoundedRectangle(Freeze(new SolidColorBrush(_light)), null, new Rect(cx - reach, cy + drop * _k - half, 2 * reach, 2 * half), half, half);
    }

    private LinearGradientBrush Fade(double from, double to, (double Offset, double Alpha)[] stops) => Fade(from, to, stops, _light, 1);

    private static LinearGradientBrush Fade(double from, double to, (double Offset, double Alpha)[] stops, Color color, double strength)
    {
        var brush = new LinearGradientBrush { MappingMode = BrushMappingMode.Absolute, StartPoint = new Point(from, 0), EndPoint = new Point(Math.Max(from + 1, to), 0) };
        foreach (var (offset, alpha) in stops) brush.GradientStops.Add(new GradientStop(Color.FromArgb((byte)Math.Round(alpha * strength * 255), color.R, color.G, color.B), offset));
        brush.Freeze();
        return brush;
    }

    private void Polygon(StreamGeometryContext g, List<LiquidPoint> points, double ox, double oy)
    {
        if (points.Count < 3) return;
        g.BeginFigure(new Point(ox + points[0].X * _k, oy + points[0].Y * _k), true, true);
        for (int i = 1; i < points.Count; i++) g.LineTo(new Point(ox + points[i].X * _k, oy + points[i].Y * _k), true, false);
    }

    private static void Circle(StreamGeometryContext g, double x, double y, double r)
    {
        if (!(r > 0)) return;
        // Two half arcs, turning the same way as the bodies, so overlaps add up instead of cancelling.
        g.BeginFigure(new Point(x - r, y), true, true);
        g.ArcTo(new Point(x + r, y), new Size(r, r), 0, false, SweepDirection.Counterclockwise, true, false);
        g.ArcTo(new Point(x - r, y), new Size(r, r), 0, false, SweepDirection.Counterclockwise, true, false);
    }

    private void NeckFigure(StreamGeometryContext g, IslandLiquid.Neck n, double ox, double oy)
    {
        Point P(LiquidPoint p) => new(ox + p.X * _k, oy + p.Y * _k);
        g.BeginFigure(P(n.P1), true, true);
        g.BezierTo(P(n.H1), P(n.H3), P(n.P3), true, false);
        g.LineTo(P(n.P4), true, false);
        g.BezierTo(P(n.H4), P(n.H2), P(n.P2), true, false);
    }

    private static T Freeze<T>(T freezable) where T : Freezable { if (freezable.CanFreeze) freezable.Freeze(); return freezable; }

    // ----- Content -----

    // The song of a track change shown on the island (MainWindow.AttentionStarted); null for a notice.
    private TrackNoticeContent? Track => _item is { Kind: AttentionKind.Track } ? _item.Payload as TrackNoticeContent : null;

    // spoken: the words for a screen reader, in which a verification code is not dots but a note that it is hidden.
    private (string Title, string Summary) Texts(bool spoken = false)
    {
        if (_item is { Kind: AttentionKind.Summary, Payload: int count })
            return (NoticeText.Count(count), Loc.T("在 BrimDeck 安静期间收到", "Arrived while BrimDeck kept quiet"));
        if (Track is { } track) return (track.Title, track.Artist);
        if (Notice is not { } notice) return ("", "");
        var (title, summary) = NoticeText.Presented(notice, !Settings.CodesHidden ? CodeMask.Off : spoken ? CodeMask.Spoken : CodeMask.Dots);
        if (NoticeClock.Live(notice.Timing, DateTimeOffset.UtcNow, TimeZoneInfo.Local) is { } live) summary = live;
        if (title.Length == 0) title = notice.AppName;
        if (_item is { Count: > 1 } item) summary = (summary.Length > 0 ? summary + " · " : "") + NoticeText.Count(item.Count);
        return (title, summary);
    }

    private TextBlock? _announced;

    // The title's color: a notice of BrimDeck's own may name one (NoticeInput.Ink), as a theme key or a color made readable.
    private string TitleInk()
    {
        if (_look.HighContrast || Notice is not { Origin: NoticeOrigin.Internal, Ink: { Length: > 0 } ink }) return _look.Primary;
        if (ink.StartsWith('#')) return PanelTheme.Readable(ink, PanelThemes.TextContrast);
        try { return PanelTheme.Hex(ink); } catch (KeyNotFoundException) { return _look.Primary; }
    }

    // Where the icon and the words sit when they fit: the sender's choice for this notice, else in the middle.
    private NoticeAlign Align => Notice?.Align ?? NoticeAlign.Center;

    // The icon and the words, laid out inside the island's content area at the island's scale: together at the left, in the middle
    // or at the right of it (Align) when they fit. Words longer than the area start at the left and scroll through once they have
    // been read from the start, and start again; without animations they end in an ellipsis.
    private void BuildContent() => BuildContentCore(_reboundUsed ? _targetWidth : _island.Width, measureOnly: false, out _, out _);

    // measureOnly: lays nothing out and returns the width the content asks for, with the room its buttons take (buttons).
    private double BuildContentCore(double layoutWidth, bool measureOnly, out bool usedIcon, out double buttons)
    {
        if (!measureOnly)
        {
            ClearContent();
            _buttons.Children.Clear();
            _announced = null;
        }
        usedIcon = false; buttons = 0;
        if (_item is null || Form == IslandForm.Line) return 0;
        double scale = _shape.Scale, inset = _shape.Inset, available = Math.Max(0, layoutWidth - 2 * inset);
        // In a part's place the words have the part's width, from its left; a part narrower than the icon and a few words leaves
        // the icon out.
        double origin = 0;
        if (_part is { } part)
        {
            inset = Math.Round(4 * scale);
            origin = part.X - _island.X;
            available = Math.Max(0, part.Width - 2 * inset);
        }
        double plate = Math.Round(20 * scale), gap = Math.Round(8 * scale);
        // The buttons take their room at the right; the words have what is left.
        double buttonsUsed = buttons = BuildButtons(scale, inset, available, measureOnly);
        available = Math.Max(0, available - buttonsUsed);
        // A call's ringing time, or what a coding agent waits for, at the right (IslandNotice.Marks.cs).
        double trailingUsed = BuildTrailing(scale, origin + inset, available, gap, measureOnly);
        available = Math.Max(0, available - trailingUsed);
        bool withIcon = (OwnLooks(_item) || Notice?.HideIcon != true) && available >= plate + gap + 48 * scale;
        usedIcon = withIcon;
        if (!withIcon) plate = gap = 0;
        var (title, summary) = Texts();
        if (measureOnly)
        {
            string chain = UI.PanelFont.Source;
            var mainStyle = new TextStyle(chain, (float)(12.5 * scale), FontWeights.SemiBold.ToOpenTypeWeight());
            string fullText = summary.Length > 0 ? title + "  " + summary : title;
            TextTail? tail = summary.Length > 0 ? new TextTail(title.Length, new TextStyle(chain, (float)(12 * scale), FontWeights.Normal.ToOpenTypeWeight())) : null;
            double measuredW = fullText.Length > 0 ? DirectTextRenderer.Current.Layout(new LayoutRequest(fullText, mainStyle, Tail: tail)).Metrics.WidthIncludingTrailingWhitespace : 0;
            double measuredWords = (withIcon ? plate + gap : 0) + Math.Ceiling(measuredW) + 2 * scale;
            return 2 * inset + buttonsUsed + Math.Max(trailingUsed + measuredWords, buttonsUsed > 0 ? NoticeActions.WordsRoom * scale : 0);
        }
        var line = new BrowserLabel { FontFamily = UI.PanelFont, FontSize = 12.5 * scale, TextWrapping = TextWrapping.NoWrap, VerticalAlignment = VerticalAlignment.Center };
        line.Inlines.Add(new Run(title) { FontWeight = FontWeights.SemiBold, Foreground = UI.Brush(TitleInk()) });
        if (summary.Length > 0) line.Inlines.Add(new Run("  " + summary) { Foreground = UI.Brush(_look.Secondary), FontSize = 12 * scale });
        Directed(line, title + summary);
        double viewport = Math.Max(0, available - plate - gap);
        line.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double width = line.DesiredSize.Width;
        // With buttons, the room left of them is at least the words' room, or they would not show (NoticeActions.Fit).
        double words = (withIcon ? plate + gap : 0) + Math.Ceiling(width) + 2 * scale;
        if (measureOnly) return 2 * inset + buttonsUsed + Math.Max(trailingUsed + words, buttonsUsed > 0 ? NoticeActions.WordsRoom * scale : 0);
        var icon = withIcon ? Plate(plate) : new Canvas();
        // The icon is centred on the island's midline, on a whole device pixel, and the words by their ink as drawn (CompactLine.Centre):
        // centred by their line box, which holds the font's ascent and descent, Chinese stood two device pixels low.
        double middle = CompactLine.Middle(_island.Height, _dpi);
        Canvas.SetTop(icon, middle - plate / 2);
        _content.Children.Add(icon);
        var (said, saidSummary) = Settings.CodesHidden ? Texts(spoken: true) : (title, summary);
        string spoken = (Notice?.AppName is { Length: > 0 } app ? app + ": " : "") + (saidSummary.Length > 0 ? said + ", " + saidSummary : said);
        AutomationProperties.SetName(line, spoken);
        AutomationProperties.SetLiveSetting(line, AutomationLiveSetting.Polite);
        _announced = line;
        // The room left over goes before the group: none of it, half, or all.
        double shift = NoticeAligns.Shift(viewport, width, Align);
        Canvas.SetLeft(icon, origin + inset + shift);
        var window = new Canvas { Width = viewport - shift, Height = _island.Height, ClipToBounds = true };
        Canvas.SetLeft(window, origin + inset + shift + plate + gap);
        _content.Children.Add(window);
        CompactLine.Centre(line, _island.Height / 2, _dpi);
        window.Children.Add(line);
        if (width <= viewport) return layoutWidth;
        if (!Soft.Enabled) { line.Width = viewport; line.TextTrimming = TextTrimming.CharacterEllipsis; return layoutWidth; }
        Scroll(line, width - viewport, (width - viewport) / (32 * scale));
        return layoutWidth;
    }

    // Stops the scrolling of the words that show (Scroll); null while none scroll.
    private Action? _scrollStop;

    private void ClearContent()
    {
        _scrollStop?.Invoke(); _scrollStop = null;
        _content.Children.Clear();
    }

    // How long words that scroll rest at their start and at their end, in seconds.
    private const double ScrollHold = 1.2;

    // Words longer than their room are read from the start, carried along at an even pace to their end, held there, and put
    // back at the start, round after round. Only the carrying is an animation; a timer waits out the holds. As one animation
    // over the whole round, as at first, WPF ran every frame of the display for as long as the notice showed, the holds
    // included, which cost more processor time than the notice's own motion.
    private void Scroll(TextBlock line, double travel, double seconds)
    {
        var move = new TranslateTransform();
        line.RenderTransform = move;
        bool stopped = false, atEnd = false;
        var hold = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(ScrollHold) };
        hold.Tick += (_, _) =>
        {
            hold.Stop();
            if (stopped) return;
            if (atEnd) { atEnd = false; move.X = 0; hold.Start(); return; }
            var carry = new DoubleAnimation(0, -travel, TimeSpan.FromSeconds(Math.Max(.01, seconds))) { FillBehavior = FillBehavior.Stop };
            LimitFrames(carry);
            carry.Completed += (_, _) => { if (stopped) return; atEnd = true; hold.Start(); };
            // The words' place once the animation is over, set before it starts: they stay there when it ends.
            move.X = -travel;
            move.BeginAnimation(TranslateTransform.XProperty, carry);
        };
        hold.Start();
        _scrollStop = () => { stopped = true; hold.Stop(); move.BeginAnimation(TranslateTransform.XProperty, null); };
    }

    // The notice's buttons at the right of the island, when the island shows any (NoticeActions.OnIsland: the panel opens on a click,
    // or on hover after a delay long enough to reach a button, or a coding agent waits): its sender's, copying a verification
    // code, opening the source application, as many of the first two as leave the words their room (NoticeActions.Fit). An
    // agent's approval shows "允许" and "拒绝"; its question the options of a single question when they all fit, else a button
    // that opens the notices page. Returns the width they take with the gap before them. A click on a button does what it says;
    // anywhere else on the notice opens the notices page as before.
    private double BuildButtons(double scale, double inset, double available, bool measureOnly = false)
    {
        if (_item is not { Kind: AttentionKind.Notice } || Notice is not { } notice) return 0;
        bool ask = AgentAsk(notice) is not null;
        if (!NoticeActions.OnIsland(Settings.ClickToExpand, Settings.OpenDelay, Form, _part is not null, Settings.NoticeHoverStays, ask)) return 0;
        bool offerCode = !ClipboardNotices.Owns(notice) && !MemoryNotice.Owns(notice) && NoticeCodes.Code(notice, Settings.NoticeCodeCopy) is not null;
        var picked = !ask ? NoticeActions.Pick(Center.Buttons(notice), offerCode, Center.CanOpen(notice))
            : notice.Questions.Count > 0 ? NoticeActions.ForQuestions(notice.Questions) : NoticeActions.ForApproval(Center.Buttons(notice));
        if (picked.Count == 0) return 0;
        double islandHeight = _restMonitor.Height > 0 ? _restMonitor.Height : _island.Height;
        double height = Math.Round(Math.Min(22 * scale, Math.Max(12, islandHeight - 8 * scale))), gap = Math.Round(6 * scale), side = Math.Round(9 * scale);
        // A label is cut so that one button always leaves the words their room, on a narrow island too.
        double labelRoom = Math.Clamp(available - NoticeActions.WordsRoom * scale - 2 * side - gap, 28 * scale, NoticeActions.LabelRoom * scale);
        // An option whose label would end in an ellipsis (Face): it could not be told from the others.
        bool cut = false;
        if (measureOnly)
        {
            var btnStyle = new TextStyle(UI.PanelFont.Source, (float)(11.5 * scale), FontWeights.SemiBold.ToOpenTypeWeight());
            double MeasureBtn(NoticeActions.Button button)
            {
                string text = button.Label;
                double w = text.Length > 0 ? DirectTextRenderer.Current.Layout(new LayoutRequest(text, btnStyle)).Metrics.WidthIncludingTrailingWhitespace : 0;
                if (w > labelRoom)
                {
                    if (button.Short is { } shorter)
                    {
                        w = shorter.Length > 0 ? DirectTextRenderer.Current.Layout(new LayoutRequest(shorter, btnStyle)).Metrics.WidthIncludingTrailingWhitespace : 0;
                    }
                    else if (button.Kind == NoticeActions.ButtonKind.Choice) cut = true;
                }
                return Math.Ceiling(Math.Min(w, labelRoom)) + 2 * side;
            }
            var widths = new double[picked.Count];
            for (int i = 0; i < picked.Count; i++) widths[i] = MeasureBtn(picked[i]);
            int fitCount = NoticeActions.Fit(widths, gap, available, NoticeActions.WordsRoom * scale);
            if (picked[0].Kind == NoticeActions.ButtonKind.Choice && (fitCount < widths.Length || cut))
            {
                double ansW = MeasureBtn(NoticeActions.AnswerOnPage);
                fitCount = NoticeActions.Fit([ansW], gap, available, NoticeActions.WordsRoom * scale);
                return fitCount == 0 ? 0 : ansW + gap;
            }
            if (fitCount == 0) return 0;
            double sumW = gap * (fitCount - 1);
            for (int i = 0; i < fitCount; i++) sumW += widths[i];
            return sumW + gap;
        }
        var faces = picked.Select(Face).ToList();
        int shown = NoticeActions.Fit([.. faces.Select(face => face.DesiredSize.Width)], gap, available, NoticeActions.WordsRoom * scale);
        // A question's options show all or none, and whole: with some left out or cut, the button that opens the notices page
        // takes their place.
        if (picked[0].Kind == NoticeActions.ButtonKind.Choice && (shown < faces.Count || cut))
        {
            faces = [Face(NoticeActions.AnswerOnPage)];
            shown = NoticeActions.Fit([faces[0].DesiredSize.Width], gap, available, NoticeActions.WordsRoom * scale);
        }
        if (shown == 0) return 0;
        double total = faces.Take(shown).Sum(face => face.DesiredSize.Width) + gap * (shown - 1);
        if (measureOnly) return total + gap;
        // From the right edge of the content's room, the first button leftmost.
        double x = inset + available - total;
        foreach (var face in faces.Take(shown))
        {
            Canvas.SetLeft(face, x); Canvas.SetTop(face, CompactLine.Top(_island.Height, height, _dpi));
            _buttons.Children.Add(face);
            x += face.DesiredSize.Width + gap;
        }
        return total + gap;

        Border Face(NoticeActions.Button button)
        {
            var label = new BrowserLabel
            {
                // One line: the application's style for TextBlock wraps, which put a long label in two lines over the button's edges.
                Text = button.Label, FontFamily = UI.PanelFont, FontSize = 11.5 * scale, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap,
                MaxWidth = labelRoom, Foreground = button.Primary ? Freeze(new SolidColorBrush(Color.FromRgb(_look.Surface.R, _look.Surface.G, _look.Surface.B))) : UI.Brush(_look.Primary)
            };
            // Where the whole label has no room, its shorter form says it rather than an ellipsis.
            if (button.Short is { } brief || button.Kind == NoticeActions.ButtonKind.Choice)
            {
                label.MaxWidth = double.PositiveInfinity;
                label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                if (label.DesiredSize.Width > labelRoom)
                {
                    if (button.Short is { } shorter) label.Text = shorter;
                    else cut = true;
                }
                label.MaxWidth = labelRoom;
            }
            // The label is centred in the button by its ink as drawn (CompactLine.Centre), as the words beside it are on the island.
            CompactLine.Centre(label, height / 2, _dpi);
            var face = new Border
            {
                Height = height, CornerRadius = new CornerRadius(height / 2), Padding = new Thickness(side, 0, side, 0), Child = label,
                Background = UI.Brush(button.Primary ? _look.Primary : _look.Fill), Cursor = Cursors.Hand, SnapsToDevicePixels = true
            };
            AutomationProperties.SetName(face, button.Label);
            if (!button.Primary)
            {
                face.MouseEnter += (_, _) => face.Background = UI.Brush(_look.Hover);
                face.MouseLeave += (_, _) => face.Background = UI.Brush(_look.Fill);
            }
            else
            {
                face.MouseEnter += (_, _) => face.Opacity = .86;
                face.MouseLeave += (_, _) => face.Opacity = 1;
            }
            // On a button the pointer is about to click, not resting on the notice: the panel does not open under it meanwhile.
            face.MouseEnter += (_, _) => _hoverOpen.Stop();
            face.MouseLeave += (_, _) => { if (_hit.IsMouseOver || OverGap()) RestHover(); };
            face.MouseLeftButtonDown += (_, e) => e.Handled = true;
            face.MouseLeftButtonUp += (_, e) => { e.Handled = true; if (_item is not null && !_leaving) Press(notice, button); };
            face.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            return face;
        }
    }

    // What a button of the island does. One that could not do it (the clipboard was held, nothing opened) leaves the notice as it is.
    private async void Press(Notice notice, NoticeActions.Button button)
    {
        if (_pressing) return;
        _pressing = true;
        try
        {
            switch (button.Kind)
            {
                // A planner reminder's buttons act on this island's panel ("查看日程" opens its planner).
                case NoticeActions.ButtonKind.Sender when button.Action is { } action && AgendaReminders.Owns(notice):
                    _deck.AgendaReminderAction(notice, action.Key);
                    break;
                case NoticeActions.ButtonKind.Sender when button.Action is { } action:
                    await Center.RunAsync(notice, action);
                    break;
                case NoticeActions.ButtonKind.CopyCode:
                    // Only this click puts the code on the clipboard, as the notices page's button does.
                    if (NoticeCodes.Code(notice, Settings.NoticeCodeCopy) is { } code && NoticeCodeClipboard.Copy(code.CopyText)) { Center.Hub.MarkViewed(notice.Id); Center.Withdraw(notice.Id); }
                    break;
                // An option of a coding agent's question answers it, as "提交" on the notices page does with that option picked.
                case NoticeActions.ButtonKind.Choice when button.Answer is { } answer:
                    Center.Answer(notice, [answer]);
                    break;
                case NoticeActions.ButtonKind.Page:
                    OpenPage(byKey: false, acted: true);
                    break;
                case NoticeActions.ButtonKind.OpenApp:
                    bool opened = await Center.OpenAsync(notice);
                    // The notice may have ended or been replaced while the application started.
                    if (_item is null || _leaving || Notice?.Id != notice.Id) break;
                    if (opened) Center.Dismiss(_deck, reportToSource: false); else OpenPage(byKey: false, acted: true);
                    break;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException or System.ComponentModel.Win32Exception) { }
        finally { _pressing = false; }
    }

    private bool _pressing;

    // The notice's picture (a contact's avatar) round; else the application's own icon; without one, its first letter in its color
    // on a plate tinted with it (a bell for a summary).
    private FrameworkElement Plate(double size)
    {
        // A track change shows the song's cover, as the music part does.
        if (Track is { } track) return MusicVisuals.Cover(track.Cover, size, Math.Round(size * .22), look: PanelTheme.Main);
        var notice = Notice;
        // A quota's notice shows its ring (QuotaNotices).
        if (notice is not null && QuotaNotices.IslandMark(notice, Settings, PanelLook.Of(_deck), size) is { } quota) return quota;
        // A call and a coding agent's question or approval have marks of their own (IslandNotice.Marks.cs).
        if (OwnMark(size) is { } mark) return mark;
        if (notice is not null && NoticeLetter.ShowsPicture(notice, Settings) && Center.Icons.Get(notice.Picture, out _) is { } avatar) return NoticeLetter.Round(avatar, size);
        var image = _item?.Kind == AttentionKind.Summary ? null : Center.Icons.Get(notice?.IconRef, out _);
        var accent = notice is null ? PanelTheme.ColorOf("accent") : _look.AppColor(Center.Icons.AccentFor(notice, Settings.NoticeRule(notice.AppKey)));
        // The application's icon round, as the collapsed row shows it (CompactStacks.Icon).
        if (notice is not null && _item?.Kind != AttentionKind.Summary) return CompactStacks.Icon(image, size, _shape.Scale, PanelLook.Of(_deck), notice.AppName, accent, notice.IconRef);
        return NoticeLetter.Plate(notice?.AppName, size, accent, bell: notice is null, look: PanelLook.Of(_deck));
    }

    private void IconLoaded(string iconRef)
    {
        if (_leaving || Notice?.IconRef != iconRef && Notice?.Picture != iconRef && !OwnMarkIcon(iconRef)) return;
        BuildContent();
    }

    // A text in a right-to-left language reads and aligns from the right (NoticeText.RightToLeft).
    internal static TextBlock Directed(TextBlock block) => Directed(block, block.Text);

    private static TextBlock Directed(TextBlock block, string text)
    {
        block.FlowDirection = NoticeText.RightToLeft(text) ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        return block;
    }

    // Screen readers hear the new notice once, politely, without the window taking focus.
    private void Announce()
    {
        // A song's title is not read out at every track change: the music part never announced it either.
        if (Track is not null) return;
        if (_announced is null || !AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged)) return;
        (UIElementAutomationPeer.FromElement(_announced) ?? UIElementAutomationPeer.CreatePeerForElement(_announced))?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private static DoubleAnimation Fade(double to, double milliseconds, Action? completed = null)
    {
        var animation = new DoubleAnimation(to, TimeSpan.FromMilliseconds(Math.Max(1, milliseconds))) { EasingFunction = Soft.Out };
        LimitFrames(animation);
        if (completed is not null) animation.Completed += (_, _) => completed();
        return animation;
    }

    // A layer of the drawing, drawn by its delegate whenever it is invalidated.
    // kept: it is drawn once and kept as a picture, together with what its effect makes of it (the effect is the layer's, the
    // picture belongs to the element around it), so a frame that only changes how strongly it shows (Shown) neither draws nor
    // blurs anything. The island's own shadow is kept the same way (MainWindow.Shadow.cs).
    private sealed class Layer : FrameworkElement
    {
        public Action<DrawingContext>? Draw;
        // False until the window has laid the island out: nothing is drawn then.
        public Func<bool>? Ready;
        private readonly Canvas? _keeper;
        private readonly BitmapCache? _picture;
        private readonly Bounds? _bounds;
        // What the layer shows, in a visual of its own under it: a frame of the motion draws into it at once (DrawNow). Drawn
        // through OnRender alone, every layer a frame changes took a layout pass of its own as well.
        private readonly DrawingVisual _drawn = new();
        public Layer(bool kept = false)
        {
            IsHitTestVisible = false;
            AddVisualChild(_drawn);
            if (!kept) return;
            _picture = new BitmapCache { SnapsToDevicePixels = true };
            _keeper = new Canvas { IsHitTestVisible = false, Children = { (_bounds = new Bounds()), this } };
        }
        // What stands in the window's tree for this layer.
        public UIElement Element => (UIElement?)_keeper ?? this;
        private bool _pendingDrawing;
        private bool _allowCache = true;
        public void SetCacheAllowed(bool allowed)
        {
            _allowCache = allowed;
            if (_keeper is null) return;
            if (!allowed && _keeper.CacheMode is not null) _keeper.CacheMode = null;
            else if (allowed && _keeper.Opacity > 0 && _keeper.CacheMode is null && Ready?.Invoke() != false) _keeper.CacheMode = _picture;
        }
        public void ReleaseCache()
        {
            if (_keeper is { CacheMode: not null }) _keeper.CacheMode = null;
        }
        public double Shown
        {
            set
            {
                var element = Element;
                if (element.Opacity == value) return;
                element.Opacity = value;
                if (value > 0 && _allowCache && _keeper is { CacheMode: null }) _keeper.CacheMode = _picture;
                if (value > 0 && _pendingDrawing) DrawNow();
            }
        }

        // The picture is drawn at the display's scale and reaches past the layer and its blur by whole device pixels: one whose
        // edge fell between pixels is resampled when drawn. WPF already draws it at the system's DPI, so it is asked only for
        // what this monitor's scale adds. Called when the layer's size, its effect or the scale changes.
        public void Fit(double scale, double width, double height)
        {
            if (_keeper is null || !(scale > 0)) return;
            double render = scale / MainWindow.SystemScale;
            if (_picture!.RenderAtScale != render) _picture.RenderAtScale = render;
            // The line's bloom and the capsule's backlight use different layers. Only a layer that shows needs a cached surface.
            if (_keeper.Opacity > 0 && _allowCache && _keeper.CacheMode is null && Ready?.Invoke() == true) _keeper.CacheMode = _picture;
            double spread = Effect switch { BlurEffect blur => blur.Radius, DropShadowEffect shadow => shadow.BlurRadius + shadow.ShadowDepth, _ => 0 };
            double reach = Math.Ceiling((spread + 2) * scale) / scale;
            var area = new Rect(-reach, -reach, Math.Ceiling((width + reach) * scale) / scale + reach, Math.Ceiling((height + reach) * scale) / scale + reach);
            if (_bounds!.Area == area) return;
            _bounds.Area = area; _bounds.InvalidateVisual();
        }
        protected override int VisualChildrenCount => 1;
        protected override Visual GetVisualChild(int index) => index == 0 ? _drawn : throw new ArgumentOutOfRangeException(nameof(index));

        // Draws the layer now. InvalidateVisual still draws it with the next layout pass, for what changes it seldom.
        public void DrawNow()
        {
            // A theme or layout change also invalidates the other form's lights. Draw a hidden light when it first appears.
            _pendingDrawing = _keeper is { Opacity: 0 };
            if (_pendingDrawing) return;
            using var context = _drawn.RenderOpen();
            if (Ready?.Invoke() != false) Draw?.Invoke(context);
        }
        protected override void OnRender(DrawingContext drawingContext) => DrawNow();

        // Draws nothing that shows: it gives the kept picture its bounds.
        private sealed class Bounds : FrameworkElement
        {
            public Rect Area;
            public Bounds() { IsHitTestVisible = false; }
            protected override void OnRender(DrawingContext drawingContext) { if (!Area.IsEmpty && Area.Width > 0 && Area.Height > 0) drawingContext.DrawRectangle(Brushes.Transparent, null, Area); }
        }
    }
}
