using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using BrimDeck.Core;
using BrimDeck.Native;

namespace BrimDeck;

// Resizing by dragging, one gesture for both forms, as ftop's panel resizes and its strip fits:
// - Open, on any page (AI usage, system monitor, media), the bottom edge changes the page's height, a side edge its width (both
//   sides move, so the panel keeps the centre it opened with; see SetExpanded) and a bottom corner both. Each page keeps its own size
//   and lays itself out for it as it changes.
//   The handle above the clock does not resize: dragging it closes the panel and moves the collapsed surface (MainWindow.Move.cs).
// - Collapsed, either end of the notch, the capsule or the line changes its width. Pointing at an end shows the resize cursor
//   instead of opening the panel. The content reflows as the width changes: the readings, the rings and the lyric take what
//   fits. A width set this way is kept, so the surface no longer widens to its content; a double click on an end turns that
//   back on or off (the line returns to its usual length), or starts moving the surface, as the settings choose (MainWindow.Move.cs).
//   The settings can also turn the ends' handles off; the resize shortcut still changes the width then.
// The grips and their hints are a layer over the window (ResizeGripLayer); where they are is ResizeGrips's. The pointer is
// followed both by mouse messages on the layer and by TrackPointer's polling, which also sees it when the messages go to another
// window, and arms the collapsed surface's end before the pointer reaches it.
// The surface trails the pointer on a spring (Spring, in Core): it lags a little while dragging, settles with a slight give when the
// pointer stops, and near a limit the drag meets growing resistance instead of a wall. The size is saved once the spring has come
// to rest after the button is released. The window already has the largest size either form can take (ApplySettings), so each
// frame resizes only the surface; the window itself never changes, and the panel neither opens nor closes.
// The resize shortcut (KeyboardResize) does what a drag does, one step per press of an arrow key, on the same spring and within
// the same limits, so a panel can be sized without the mouse.
public partial class MainWindow
{
    private ResizeGripLayer _grips = null!;
    private ResizeEdges _resizeEdge, _hoverEdge;
    private bool _resizeCompact, _resizeChanged, _resizeSettling, _springHooked;
    // The size is moving for the resize shortcut, and the edges it moves (lit as a drag lights them).
    private bool _resizeByKey;
    private ResizeEdges _keyEdges;
    private Point _resizeStart;
    private (double Width, double Height) _resizeFrom;
    private Spring _springWidth, _springHeight;
    private CompactStyle _resizeStyle;
    private WeatherViewStyle _resizeWeatherStyle;
    private TimeSpan _springTime;
    // How far inside the open panel, in DIPs, its handles start to show as the pointer nears an edge; how far outside its grips a
    // pointer that left the panel still counts as reaching for them, and how long at most the panel keeps waiting while the pointer
    // stays there (after the collapse delay set by the user, checking every 120 ms); how long the panel stays after a resize that
    // ended with the pointer outside it.
    private const double HintReach = 44, GripSlack = 36;
    private const int GripHold = 1500, ResizeLinger = 1200;
    private long _leftAt;

    private bool Dragging => _resizeEdge != ResizeEdges.None;
    // Dragging, or settling after the button was released.
    private bool Resizing => Dragging || _resizeSettling;
    internal bool IsResizing => Resizing;
    // The page being resized, and when its content was last laid out again during the drag.
    private DeckPage _resizePage;
    private long _resizeRendered;
    // The widest a page can be on this monitor, and the limits of the page being resized.
    private double PageMaxWidth => DeckPages.MaxWidthOn(WorkDip.Width, _scale);
    private (double MinWidth, double MaxWidth, double MinHeight, double MaxHeight) PageLimits => PageLimitsOf(_resizePage);
    private (double MinWidth, double MaxWidth, double MinHeight, double MaxHeight) PageLimitsOf(DeckPage page)
    {
        var (minWidth, _, minHeight, maxHeight) = DeckPages.Limits(Settings, page);
        return (minWidth, Math.Max(minWidth, PageMaxWidth), minHeight, maxHeight);
    }

    private void InitializeResize()
    {
        _grips = new ResizeGripLayer();
        Stage.Children.Add(_grips);
        _grips.MouseMove += GripMove;
        _grips.MouseLeftButtonDown += GripDown;
        _grips.MouseLeftButtonUp += (_, e) => { if (Lifting) { e.Handled = true; LiftReleased(); } else if (_movePressed) { e.Handled = true; EndMovePress(); } else if (Dragging) { e.Handled = true; EndResize(); } };
        _grips.LostMouseCapture += (_, _) => { if (Lifting) LiftReleased(); else if (_movePressed) EndMovePress(); else if (Dragging) EndResize(); };
        // The grips outside the panel are part of it: arriving there from the panel is not leaving it.
        _grips.MouseEnter += (_, _) => { if (_expanded) PointerChanged(true); };
        _grips.MouseLeave += (_, _) =>
        {
            if (Dragging || Lifting) return;
            SetHoverEdge(ResizeEdges.None);
            if (_expanded && !Island.IsMouseOver) PointerChanged(InsideOpenPanel(WindowsHost.Cursor()));
        };
        Island.SizeChanged += (_, _) => UpdateGrips();
        Closed += (_, _) => StopSpring();
    }

    // Which form the grips take now: the open monitor page, the collapsed surface, or none (another page, a preview, hidden,
    // powering off).
    private bool PanelResizable => _expanded && !_preview && IsVisible && !IsSuppressed && !_poweringOff;
    // The open panel's grips, its sides and bottom and the handle above the clock, unless the settings turn them off ("面板把手").
    private bool PanelGrips => PanelResizable && Settings.PanelHandles;
    private bool CompactResizable => !_expanded && !_preview && IsVisible && !IsSuppressed && !_poweringOff && !IslandFromLine;

    // The island's box in the window's coordinates, where the grip layer draws.
    private DipRect IslandBox()
    {
        if (PresentationSource.FromVisual(Island) is null || Island.ActualWidth <= 0) return default;
        var origin = Island.TranslatePoint(new Point(), Stage);
        return new DipRect(origin.X, origin.Y, Island.ActualWidth, Island.ActualHeight);
    }

    // Anchor the side handles to the shared toolbar, independently of each page's body row.
    private double GripHeaderHeight => _header.Height * _scale;

    // Brings the layer up to date with the island; cheap when nothing changed.
    private void UpdateGrips()
    {
        if (_grips is null) return;
        if (_moveArmed) { ShowMoveGrips(); return; }
        // Under mouse pass-through the grips are not offered, nor the open panel's or the collapsed ones when the settings turn
        // them off; the resize shortcut still works.
        // A notice covering the island takes the collapsed ones away (SetIslandCovered): dragging them would resize the island under it.
        var form = PanelGrips && !PanelIgnoresPointer ? ResizeGripLayer.Form.Panel
            : CompactResizable && !_islandCovered && !ClickThrough && Settings.GripDoubleClick != GripDoubleClick.Off || Resizing && _resizeCompact ? ResizeGripLayer.Form.Compact : ResizeGripLayer.Form.None;
        if (Resizing && !_resizeCompact) form = ResizeGripLayer.Form.Panel;
        _grips.Show(form, IslandBox(), GripHeaderHeight, PanelRadius, EffectiveStyle == CompactStyle.Line);
        if (form == ResizeGripLayer.Form.None && _hoverEdge != ResizeEdges.None && !Dragging && !Lifting) SetHoverEdge(ResizeEdges.None);
    }

    // From TrackPointer, which polls the cursor: arms the collapsed surface's end the pointer is at, and shows the open panel's
    // handles as the pointer nears them. Returns the grip under the pointer.
    private ResizeEdges TrackGrips(Point screen)
    {
        // At rest collapsed (no animation/resize in flight and island dimensions match the grip rect), skip repeated TranslatePoint calls.
        long now = Environment.TickCount64;
        bool settledCompact = !_expanded && !Resizing && !_moveArmed && _grips.Shape == ResizeGripLayer.Form.Compact
            && now > _collapseEnds + 100 && now > _contentResizeEnds + 100
            && Island.ActualWidth == _grips.Rect.Width && Island.ActualHeight == _grips.Rect.Height;
        if (!settledCompact) UpdateGrips();
        if (_grips.Shape == ResizeGripLayer.Form.None || PresentationSource.FromVisual(Stage) is null) return ResizeEdges.None;
        var point = Stage.PointFromScreen(screen);
        var edge = _grips.EdgeAt(point);
        if (_grips.Shape == ResizeGripLayer.Form.Compact) { _grips.Arm(edge); return edge; }
        var r = _grips.Rect;
        // The distance to the nearest grip: zero on one, growing inside the panel; nothing above the header.
        double near = 0;
        if (point.Y >= r.Y + GripHeaderHeight && point.X >= r.X - ResizeGrips.PanelOuter && point.X <= r.Right + ResizeGrips.PanelOuter && point.Y <= r.Bottom + ResizeGrips.PanelOuter)
        {
            double distance = Math.Max(0, Math.Min(Math.Min(point.X - r.X, r.Right - point.X), r.Bottom - point.Y) - ResizeGrips.PanelInner);
            near = 1 - Math.Clamp(distance / HintReach, 0, 1);
        }
        // The handle above the clock shows as the pointer nears it in the header.
        double nearTop = 0;
        if (point.X >= r.X && point.X <= r.Right && point.Y >= r.Y && point.Y <= r.Y + GripHeaderHeight)
        {
            var top = ResizeGrips.PanelTop(r);
            double distance = Math.Max(Math.Max(0, Math.Abs(point.X - (top.X + top.Width / 2)) - top.Width / 2), Math.Max(0, point.Y - top.Bottom));
            nearTop = 1 - Math.Clamp(distance / HintReach, 0, 1);
        }
        _grips.Near(near, nearTop);
        // Messages reach the layer while it is on top; when another window has them, the polling still lights the edge.
        if (!_grips.IsMouseOver) SetHoverEdge(edge);
        return edge;
    }

    // Whether the pointer, a place on screen in physical pixels, is on a grip the layer offers now.
    private bool OnGrip(Point screen)
        => _grips is { Shape: not ResizeGripLayer.Form.None } grips && PresentationSource.FromVisual(Stage) is not null
            && grips.EdgeAt(Stage.PointFromScreen(screen)) != ResizeEdges.None;

    private bool NearGrips(Point screen)
    {
        if (!PanelGrips || PresentationSource.FromVisual(Stage) is null) return false;
        var area = ResizeGrips.PanelArea(IslandBox());
        var point = Stage.PointFromScreen(screen);
        return point.X >= area.X - GripSlack && point.X <= area.Right + GripSlack && point.Y >= area.Y + GripHeaderHeight && point.Y <= area.Bottom + GripSlack;
    }

    private void SetHoverEdge(ResizeEdges edge)
    {
        if (edge == _hoverEdge) return;
        _hoverEdge = edge;
        _grips.Cursor = EdgeCursor(edge);
        if (!Resizing) _grips.Light(edge, false, "");
    }

    // The grips are in the edge's frame (MainWindow.Edge.cs); the cursor points the way the edge moves on the screen.
    private Cursor? EdgeCursor(ResizeEdges edge)
    {
        if (edge == ResizeEdges.Top) return Cursors.SizeAll;
        double fx = edge.HasFlag(ResizeEdges.Left) ? -1 : edge.HasFlag(ResizeEdges.Right) ? 1 : 0, fy = edge.HasFlag(ResizeEdges.Bottom) ? 1 : 0;
        if (fx == 0 && fy == 0) return null;
        var (x, y) = _frame.ToScreen(fx, fy);
        return x == 0 ? Cursors.SizeNS : y == 0 ? Cursors.SizeWE : x * y > 0 ? Cursors.SizeNWSE : Cursors.SizeNESW;
    }

    private void GripMove(object sender, MouseEventArgs e)
    {
        if (Lifting) { e.Handled = true; LiftDrag(); return; }
        if (_moveArmed) { if (_movePressed) { e.Handled = true; MoveDrag(); } return; }
        if (!Dragging) { if (!_resizeSettling) SetHoverEdge(_grips.EdgeAt(e.GetPosition(_grips))); return; }
        e.Handled = true;
        if (ResizeOvertaken()) return;
        var cursor = WindowsHost.Cursor();
        double scale = _pixelsPerDip > 0 ? _pixelsPerDip : 1;
        // The grips are in the edge's frame: x along the edge, y away from it (MainWindow.Edge.cs).
        var (dx, dy) = _frame.FromScreen((cursor.X - _resizeStart.X) / scale, (cursor.Y - _resizeStart.Y) / scale);
        // The open panel's size is unscaled: the pointer moves it by its move divided by the panel's scale.
        if (!_resizeCompact) { dx /= _scale; dy /= _scale; }
        // On a side edge the page's height runs along the edge and its width away from it.
        bool across = !_resizeCompact && _frame.Across;
        // Both sides move, so the length along the edge changes by twice the pointer's move.
        double along = (across ? _resizeFrom.Height : _resizeFrom.Width) + (_resizeEdge.HasFlag(ResizeEdges.Right) ? 2 * dx : _resizeEdge.HasFlag(ResizeEdges.Left) ? -2 * dx : 0);
        double away = (across ? _resizeFrom.Width : _resizeFrom.Height) + (_resizeEdge.HasFlag(ResizeEdges.Bottom) ? dy : 0);
        double width = across ? away : along;
        if (_resizeCompact)
        {
            var (min, max) = CompactWidthRange(EffectiveStyle);
            _springWidth.Target = Spring.Resist(width, min, max);
        }
        else
        {
            double height = across ? along : away;
            var (minWidth, maxWidth, minHeight, maxHeight) = PageLimits;
            _springWidth.Target = Spring.Resist(width, minWidth, maxWidth);
            _springHeight.Target = Spring.Resist(height, minHeight, maxHeight);
        }
        StartSpring();
    }

    private void GripDown(object sender, MouseButtonEventArgs e)
    {
        if (_grips.Shape == ResizeGripLayer.Form.Move)
        {
            if (_grips.OverMove(e.GetPosition(_grips))) { e.Handled = true; BeginMovePress(); }
            return;
        }
        var edge = _grips.EdgeAt(e.GetPosition(_grips));
        if (edge == ResizeEdges.None) return;
        e.Handled = true;
        // The handle above the clock lifts the panel to move it (MainWindow.Move.cs).
        if (edge == ResizeEdges.Top) { BeginLiftPress(); return; }
        bool compact = _grips.Shape == ResizeGripLayer.Form.Compact;
        var style = EffectiveStyle;
        // A double click on an end does what the settings choose (MainWindow.Move.cs).
        bool second = SecondGripPress(e);
        if (compact && second && !_resizeSettling) { GripDoubleClicked(style); return; }
        BeginResize(compact);
        _resizeSettling = false; _resizeByKey = false;
        _resizeEdge = edge; _resizeStart = WindowsHost.Cursor();
        SetHoverEdge(edge);
        _grips.Light(edge, true, SizeLabel(_resizeFrom.Width, _resizeFrom.Height));
        _grips.CaptureMouse();
    }

    // Whether a press on a grip is the second of a double click. Presses handed on by the taskbar mirror (TaskbarMirror) carry no
    // click count, so a press within the system's double-click time and distance of the previous one counts as well.
    private long _gripPressAt = long.MinValue;
    private Point _gripPressPoint;
    private bool SecondGripPress(MouseButtonEventArgs e)
    {
        long now = Environment.TickCount64;
        var point = WindowsHost.Cursor();
        bool second = e.ClickCount >= 2 || now - _gripPressAt <= GetDoubleClickTime()
            && Math.Abs(point.X - _gripPressPoint.X) <= GetSystemMetrics(36) / 2.0 && Math.Abs(point.Y - _gripPressPoint.Y) <= GetSystemMetrics(37) / 2.0; // SM_CXDOUBLECLK, SM_CYDOUBLECLK
        // A third press starts afresh rather than counting as another double click.
        _gripPressAt = second ? long.MinValue : now; _gripPressPoint = point;
        return second;
    }
    [System.Runtime.InteropServices.DllImport("user32")] private static extern uint GetDoubleClickTime();
    [System.Runtime.InteropServices.DllImport("user32")] private static extern int GetSystemMetrics(int index);

    // Starts resizing the open page or the collapsed surface, for a drag's press or the resize shortcut. A start while the same
    // form still settles picks it up where it is heading; the other form still settling is saved first. A page starts from the
    // size it shows, which a smaller monitor may hold below the saved one. Returns whether it picked up a settling resize.
    private bool BeginResize(bool compact)
    {
        RestoreFullWindowSize();
        // A notice that shows on the island leaves it and waits for the resize to end (HoldsNotices), as for a move (EnterMoveMode).
        if (compact)
        {
            if (_noticeWindow?.Item is { } shown) { _noticeWindow.HandOver(); ShowAfterBoot(shown); }
            else if (NoticeCovering) _noticeWindow?.Abort();
        }
        bool settling = SettlingHere(compact);
        if (_resizeSettling && !settling) { StopSpring(); FinishResize(); }
        if (!compact) { _monitorView?.CloseCard(); _detailPopup?.Close(); }
        if (settling) _resizeFrom = (_springWidth.Target, _springHeight.Target);
        else
        {
            var (minWidth, maxWidth, minHeight, maxHeight) = PageLimitsOf(CurrentPage);
            var (width, height) = DeckPages.Size(Settings, CurrentPage);
            _resizeFrom = compact ? (Collapsed.Surface.Width, 0) : (Math.Clamp(width, minWidth, maxWidth), Math.Clamp(height, minHeight, maxHeight));
            _springWidth = new Spring(_resizeFrom.Width); _springHeight = new Spring(_resizeFrom.Height);
            _resizeChanged = false;
        }
        _resizeCompact = compact; _resizeStyle = EffectiveStyle; _resizePage = CurrentPage; _resizeWeatherStyle = Settings.Weather.Style; Island.SettledClip = false;
        return settling;
    }

    // A resize of this form, and of the page or style still shown, is settling.
    private bool SettlingHere(bool compact) => _resizeSettling && _resizeCompact == compact && (compact ? EffectiveStyle == _resizeStyle : CurrentPage == _resizePage && (CurrentPage != DeckPage.Weather || Settings.Weather.Style == _resizeWeatherStyle));

    private string SizeLabel(double width, double height) => _resizeCompact ? $"{width:0}" : $"{width:0} × {height:0}";

#if MEM_BENCH
    // Bench only: the open page resized as a drag of its lower right corner would, out and back over a period, for ms
    // milliseconds, then back to the size it had. Reports the times between the frames WPF raised.
    internal void BenchResize(int ms, Action<string> done)
    {
        if (!_expanded || Resizing) { done("not open"); return; }
        BeginResize(false);
        _resizeSettling = false; _resizeByKey = false; _resizeEdge = ResizeEdges.Right | ResizeEdges.Bottom;
        var from = _resizeFrom;
        var (minWidth, maxWidth, minHeight, maxHeight) = PageLimits;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var gaps = new List<double>(); double last = 0; var lastTime = TimeSpan.Zero;
        EventHandler frame = null!;
        frame = (_, e) =>
        {
            var time = ((RenderingEventArgs)e).RenderingTime;
            if (time == lastTime) return;
            lastTime = time;
            double now = watch.Elapsed.TotalMilliseconds;
            gaps.Add(now - last); last = now;
            if (now >= ms || !_expanded)
            {
                CompositionTarget.Rendering -= frame;
                _springWidth.Target = from.Width; _springHeight.Target = from.Height;
                _resizeEdge = ResizeEdges.None; _resizeSettling = true;
                StartSpring();
                gaps.RemoveAt(0);
                gaps.Sort();
                done(gaps.Count == 0 ? "no frames" : $"page {CurrentPage} frames {gaps.Count} in {now:0} ms mean {gaps.Average():0.0} p50 {gaps[gaps.Count / 2]:0.0} p95 {gaps[(int)(gaps.Count * .95)]:0.0} max {gaps[^1]:0.0} over25 {gaps.Count(g => g > 25)} over40 {gaps.Count(g => g > 40)}");
                return;
            }
            double swing = Math.Sin(now / 1200 * 2 * Math.PI);
            _springWidth.Target = Spring.Resist(from.Width + 110 * swing, minWidth, maxWidth);
            _springHeight.Target = Spring.Resist(from.Height + 60 * swing, minHeight, maxHeight);
            StartSpring();
        };
        CompositionTarget.Rendering += frame;
    }
#endif
    private void StartSpring()
    {
        if (_springHooked) return;
        _springHooked = true; _springTime = TimeSpan.Zero;
        CompositionTarget.Rendering += SpringFrame;
    }
    private void StopSpring()
    {
        if (!_springHooked) return;
        _springHooked = false;
        CompositionTarget.Rendering -= SpringFrame;
    }

    // One frame of the spring: the surface takes the spring's size in whole DIPs, and only when that changed. It runs while the
    // spring moves; a pointer held still unhooks it until the next move.
    private void SpringFrame(object? sender, EventArgs e)
    {
        if (ResizeOvertaken()) return;
        var time = e is RenderingEventArgs args ? args.RenderingTime : TimeSpan.Zero;
        // WPF may raise Rendering more than once for one frame.
        if (_springTime != TimeSpan.Zero && time == _springTime) return;
        double dt = _springTime == TimeSpan.Zero ? 1 / 120.0 : (time - _springTime).TotalSeconds;
        _springTime = time;
        bool moving = _springWidth.Step(dt);
        if (!_resizeCompact) moving |= _springHeight.Step(dt);
        ApplyResize(Math.Round(_springWidth.Value), Math.Round(_springHeight.Value));
        if (moving) return;
        StopSpring();
        // The pointer held still: the row is built for the size the surface came to rest at (RowWaitsFor). After the button is
        // released FinishResize builds it, with the settings saved.
        if (_resizeCompact && !_resizeSettling) CatchUpRow();
        if (_resizeSettling) FinishResize();
        // The pointer held still during a drag: the weather page is drawn for the size it stopped at.
        else if (_weatherResizeStale && !_resizeCompact && _resizePage == DeckPage.Weather) ResizeWeather();
    }

    // Something else opened or closed the panel during the drag or while it settled (a hotkey, a full-screen rule), turned the
    // collapsed surface into another form (a maximized window turns it into the line), or switched the page: that wins. The drag
    // ends where it is and the size reached so far is kept; it is never applied to the other form or page.
    private bool ResizeOvertaken()
    {
        if (!Resizing || _resizeCompact != _expanded && (_resizeCompact ? EffectiveStyle == _resizeStyle : CurrentPage == _resizePage && (CurrentPage != DeckPage.Weather || Settings.Weather.Style == _resizeWeatherStyle))) return false;
        StopSpring();
        _resizeEdge = ResizeEdges.None; _resizeSettling = true;
        if (_grips.IsMouseCaptured) _grips.ReleaseMouseCapture();
        FinishResize();
        return true;
    }

    // The widths a drag can give the collapsed surface: the style's range on this monitor, but never narrower than what the content
    // must show (CompactMusicLayout.RequiredWidth), which the surface keeps whatever width is saved.
    private (double Min, double Max) CompactWidthRange(CompactStyle style)
    {
        var (min, max) = CollapsedGeometry.WidthRange(style, MonitorBoundsDip, WorkDip, _scale);
        return (Math.Min(max, Math.Max(min, CollapsedGeometry.SurfaceWidth(style, Collapsed.Surface.Height, _compactRequired, _scale))), max);
    }

    private void ApplyResize(double width, double height)
    {
        if (_resizeCompact)
        {
            var style = EffectiveStyle;
            var (min, max) = CompactWidthRange(style);
            width = Math.Clamp(width, min, max);
            if (width == Collapsed.Surface.Width && !Settings.CompactAutoWidth(style)) return;
            _resizeChanged = true;
            // The surface is drawn at the scale; its width is saved before it.
            Settings.SetCompactWidth(style, width / _scale); Settings.SetCompactAutoWidth(style, false);
            UpdateCollapsedGeometry();
            // The surface follows every frame; the row is built again only once in a while (RowWaitsFor).
            _rowWaits = true;
            try { SetExpanded(false, instant: true); } finally { _rowWaits = false; }
            _grips.Light(LitEdges, true, SizeLabel(Collapsed.Surface.Width, 0));
            return;
        }
        var (minWidth, maxWidth, minHeight, maxHeight) = PageLimits;
        width = Math.Clamp(width, minWidth, maxWidth);
        height = Math.Clamp(height, minHeight, maxHeight);
        if ((width, height) == DeckPages.Size(Settings, _resizePage)) return;
        bool firstFrame = !_resizeChanged;
        _resizeChanged = true;
        DeckPages.SetSize(Settings, _resizePage, width, height);
        _pageWidth = width;
        if (firstFrame) SetExpanded(true, instant: true);
        else if (!IsSuppressed && !_poweringOff)
        {
            // The same page is still open (ResizeOvertaken). Keep the hover mark, geometry, toolbar fit and
            // grips in step without reapplying panel state or notifying every data source on every spring frame.
            UpdateMotion();
            LayoutExpansion(expanded: true, wasExpanded: true, instant: true, keyboard: false);
            PlaceClock(); PlacePageCapsule();
            if (IsMusicPage) UpdateMusicPosition();
            UpdateGrips();
        }
        // The surface follows every frame. The monitor page, the usage page's columns and the model details are built again only
        // where they cross a layout step (ModelDetailsFit) and stretch in between, so they follow too; the notices page stretches
        // as it is, its header and margins following the size (FitNoticeLayout); the media page is built again whole, about 25
        // times a second during the drag. Each is built once more when the drag ends (FinishResize saves the size).
        bool stretched = _resizePage == DeckPage.Notices && NoticesContent.Visibility == Visibility.Visible && FitNoticeLayout();
        if (_resizePage == DeckPage.Monitor) RenderMonitor();
        else if (_resizePage == DeckPage.Devices) FitDevicesDuringResize();
        // The weather page draws its contents again for a new size. Drawing it (with its layout) takes long enough to hold up the
        // surface's frames, so during a drag it is drawn again only after a wait of three times what the last drawing took, at
        // least 40 ms: most frames move the surface alone. The last size is drawn when the spring rests (SpringFrame).
        else if (_resizePage == DeckPage.Weather)
        {
            _weatherResizeStale = true;
            if (Environment.TickCount64 - _resizeRendered >= _weatherResizeWait) ResizeWeather();
        }
        // The clipboard page is built again only where its sizes step; in between its columns stretch (StretchShelf). It is built
        // once more when the size is saved (FinishResize).
        else if (_resizePage == DeckPage.Clipboard) StretchShelf();
        else if (!stretched && Environment.TickCount64 - _resizeRendered >= 40)
        {
            _resizeRendered = Environment.TickCount64;
            // Columns that stay within their size step stretch; nothing else in the panel changes meanwhile.
            if (_resizePage != DeckPage.Usage || !_details || !ModelDetailsFit())
                RenderUsage(resizingColumns: _resizePage == DeckPage.Usage && !_details);
        }
        _grips.Light(LitEdges, true, SizeLabel(width, height));
    }

    // The weather page during a resize: drawn for the size the surface has now, and how long that took sets the next wait.
    private bool _weatherResizeStale;
    private long _weatherResizeWait = 40;
    private void ResizeWeather()
    {
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        RenderWeather();
        WeatherContent.UpdateLayout();
        double took = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        _weatherResizeWait = (long)Math.Clamp(took * 3, 40, 300);
        _resizeRendered = Environment.TickCount64;
        _weatherResizeStale = false;
    }

    private ResizeEdges LitEdges => _resizeEdge != ResizeEdges.None ? _resizeEdge : _resizeByKey ? _keyEdges : _hoverEdge;

    // One press (or repeat) of the resize shortcut's arrow keys. Open, Left and Right change the page's width and Up and Down its
    // height; collapsed, Left and Right change the surface's width as dragging an end does, and Up and Down do nothing. Not while
    // a drag is under way, nor where a drag could not start (a preview, hidden, powering off).
    internal void ResizeFromKeyboard(KeyboardResize.Direction direction)
    {
        bool compact = !_expanded;
        // A collapsed surface on a side edge runs down the screen: Up and Down change its length there (MainWindow.Edge.cs).
        bool horizontal = KeyboardResize.Horizontal(direction) != (compact && _frame.Across);
        if (Dragging || (compact ? !CompactResizable || !horizontal : !PanelResizable)) return;
        // A press while the surface still settles moves on from where it is heading, as holding a key repeats.
        bool settling = SettlingHere(compact);
        var limits = PageLimitsOf(CurrentPage);
        var (min, max) = !horizontal ? (limits.MinHeight, limits.MaxHeight)
            : compact ? CollapsedGeometry.WidthRange(EffectiveStyle, MonitorBoundsDip, WorkDip, _scale) : (limits.MinWidth, limits.MaxWidth);
        double current = settling ? horizontal ? _springWidth.Target : _springHeight.Target
            : Math.Clamp(compact ? Collapsed.Surface.Width : horizontal ? DeckPages.Size(Settings, CurrentPage).Width : DeckPages.Size(Settings, CurrentPage).Height, min, max);
        double next = KeyboardResize.Next(current, direction, min, max);
        // At a limit nothing moves and nothing is saved: a key held there costs nothing, and a collapsed surface that widens to
        // its content keeps doing so.
        if (next == current) return;
        // A drag still settling keeps its own ending (KeyboardResize only moves its target on).
        if (!BeginResize(compact)) { _resizeByKey = true; _keyEdges = ResizeEdges.None; }
        _resizeSettling = true;
        _keyEdges |= horizontal ? ResizeEdges.Left | ResizeEdges.Right : ResizeEdges.Bottom;
        if (horizontal) _springWidth.Target = next; else _springHeight.Target = next;
        StartSpring();
    }

    // The button is up: the spring settles where the pointer left it, and then the size is saved.
    private void EndResize()
    {
        var edge = _resizeEdge;
        _resizeEdge = ResizeEdges.None; _resizeSettling = true;
        if (_grips.IsMouseCaptured) _grips.ReleaseMouseCapture();
        _grips.Light(edge, true, "");
        if (_springHooked) return;
        FinishResize();
    }

    private void FinishResize()
    {
        bool compact = _resizeCompact, byKey = _resizeByKey;
        _resizeSettling = false; _resizeCompact = false; _resizeByKey = false; _keyEdges = ResizeEdges.None; _weatherResizeStale = false;
        // Saved like any change from the settings window, which applies it to every panel and fits the window again. A press that
        // moved nothing only fits the window again. The notices page is not built anew for what is only a copy of the
        // settings it was fitted to (FitNoticeLayout).
        _noticeResizeSaved = !compact && _resizePage == DeckPage.Notices;
        try { if (_resizeChanged) _app.UpdateSettingsFor(Profile, Settings.Copy()); else ApplySettings(); }
        finally { _noticeResizeSaved = false; }
        // The collapsed row's windows ease from the room they followed to whole items (MainWindow.CompactFlow.cs).
        if (compact) SettleCompactFlow();
        _resizeChanged = false;
        // The label leaves; the edge stays lit while the pointer is still on it.
        _hoverEdge = ResizeEdges.None;
        UpdateGrips();
        var cursor = WindowsHost.Cursor();
        SetHoverEdge(TrackGrips(cursor));
        _grips.Light(_hoverEdge, false, "");
        // A panel closed meanwhile (the expand hotkey, overtaking the resize) stays closed, even with the pointer over it.
        if (compact || !_expanded) return;
        if (Island.IsMouseOver || InsideOpenPanel(cursor)) { PointerChanged(true); return; }
        // The resize shortcut used with the pointer outside: the panel closes after the usual delay, as it would have without it
        // (one the expand hotkey opened stays, held by its pin until the pointer has been in it).
        if (byKey) { PointerChanged(false); return; }
        // A drag that made the panel larger usually ends with the pointer ahead of the edge, past the panel: the panel stays a
        // moment for the pointer to come back (TrackPointer takes it as an entry), and closes only if it does not.
        _pointerInside = false; _hover.Stop();
        _leave.Stop(); _leave.Interval = TimeSpan.FromMilliseconds(ResizeLinger); _leave.Start();
    }
}
