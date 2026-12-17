using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using BrimDeck.Core;
using BrimDeck.Native;

namespace BrimDeck;

// Moving the collapsed notch, line or capsule by dragging it, when a double click on one of its ends is set to do that
// (DeckSettings.GripDoubleClick). The double click starts move mode: the surface's outline lights in the accent color and a move
// icon covers its content (ResizeGripLayer.Form.Move). Pressing the surface and dragging lifts it into an overlay as large as the
// monitor (MoveOverlay), where it follows the pointer and is held at the places CollapsedMove gives; the notch and the line move to
// the edge nearest the pointer. The island itself is hidden meanwhile; it lays itself out on the edge being dragged to, so the
// overlay shows the size the surface takes there (a notch on a side edge stands its content in a column). Released, the surface settles in the overlay, its place is saved
// like any setting, and the island shows there again under the overlay as that fades.
// Move mode ends with the drop, Esc, a right click, a press anywhere else, or once the pointer has stayed away from the surface for
// MoveIdle; a click that does not drag keeps it. While it lasts the panel does not open, and afterwards it opens only once the
// pointer has left the surface and come back, as after a window drag.
// The open panel has a handle above its clock (ResizeGripLayer, ResizeEdges.Top) for the same move without the double click:
// dragging it closes the panel, and once the panel has closed the surface lifts into the overlay with its centre under the pointer
// and goes on as above. Released before the panel has closed, the surface still goes to where the button came up.
public partial class MainWindow
{
    private bool _moveArmed, _movePressed;
    private CompactStyle _moveStyle;
    private Point _movePress;
    private long _moveAway;
    private MoveOverlay? _moveOverlay;
    private MoveStart? _moveStart;
    private PointerPressObserver? _movePresses;
    private (double Width, double Height, double Shoulder, CornerRadius Corners, Geometry Outline)? _moveOutline;
    // How far the pointer moves with the button down, in device pixels, before the surface lifts; how far from the surface, in
    // DIPs, it still counts as on it; how long, in ms, it may stay farther away before move mode ends.
    private const double MoveThreshold = 4, MoveSlack = 24;
    private const int MoveIdle = 3000;

    private static bool Movable(CompactStyle style) => Enum.IsDefined(style);

    // The handle above the clock is pressed and the pointer has not yet moved far enough; the panel is closing for the move; the
    // button came up meanwhile.
    private bool _liftPress, _lifting, _liftReleased;
    private long _liftSince;
    private System.Windows.Threading.DispatcherTimer? _liftWait;
    private bool Lifting => _liftPress || _lifting;
    // The longest the move waits for the panel to close, in ms.
    private const int LiftWaitMost = 2000;

    private void BeginLiftPress()
    {
        _liftPress = true; _liftReleased = false; _movePress = WindowsHost.Cursor();
        SetHoverEdge(ResizeEdges.Top);
        _grips.Light(ResizeEdges.Top, true, "");
        _grips.CaptureMouse();
    }

    // Past the same distance a surface needs to lift, the panel closes; the move starts once it has.
    private void LiftDrag()
    {
        if (!_liftPress) return;
        var cursor = WindowsHost.Cursor();
        if (Math.Abs(cursor.X - _movePress.X) < MoveThreshold && Math.Abs(cursor.Y - _movePress.Y) < MoveThreshold) return;
        _liftPress = false; _lifting = true; _liftSince = Environment.TickCount64;
        _hover.Stop(); _leave.Stop(); _pointerInside = false;
        // As quickly as a hotkey closes it: the pointer is already on its way.
        SetExpanded(false, keyboard: true);
        WaitForLift();
    }

    // The closing, and a change of width that carries it on, take until these ticks; the line that opened the panel turns back first.
    private void WaitForLift()
    {
        long left = Math.Max(_collapseEnds, _contentResizeEnds) - Environment.TickCount64;
        _liftWait ??= new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Normal, Dispatcher);
        _liftWait.Stop();
        _liftWait.Interval = TimeSpan.FromMilliseconds(Math.Max(16, left));
        _liftWait.Tick -= LiftWaited; _liftWait.Tick += LiftWaited;
        _liftWait.Start();
    }

    private void LiftWaited(object? sender, EventArgs e)
    {
        _liftWait?.Stop();
        if (!_lifting) return;
        long now = Environment.TickCount64;
        if ((now < Math.Max(_collapseEnds, _contentResizeEnds) || IslandFromLine) && now - _liftSince < LiftWaitMost) { WaitForLift(); return; }
        _lifting = false;
        bool released = _liftReleased;
        _liftReleased = false;
        _hoverEdge = ResizeEdges.None; _grips.Light(ResizeEdges.None, false, "");
        // Something else opened the panel again, hid it or turned on pass-through meanwhile: no move.
        if (_expanded || _preview || ClickThrough || IsSuppressed || !IsVisible || _poweringOff || Resizing)
        {
            if (_grips.IsMouseCaptured) _grips.ReleaseMouseCapture();
            _grips.Cursor = null;
            return;
        }
        EnterMoveMode();
        _movePressed = true; _movePress = WindowsHost.Cursor();
        if (!released && !_grips.IsMouseCaptured) _grips.CaptureMouse();
        StartMoveOverlay(grabCentre: true);
        _moveOverlay?.Pointer(OnMonitor(_movePress));
        if (released) EndMovePress();
    }

    // The button came up on the handle above the clock: a press that did not drag does nothing; during the closing, the surface goes
    // to where it came up once it lifts.
    private void LiftReleased()
    {
        if (_liftPress)
        {
            _liftPress = false;
            if (_grips.IsMouseCaptured) _grips.ReleaseMouseCapture();
            _grips.Light(ResizeEdges.None, false, "");
            SetHoverEdge(_grips.EdgeAt(Mouse.GetPosition(_grips)));
            return;
        }
        _liftReleased = true;
        if (_grips.IsMouseCaptured) _grips.ReleaseMouseCapture();
    }

    // While the notch or the line is dragged, the edge and anchor it is on: the hidden island lays itself out there (UpdateCollapsedGeometry)
    // and reports its size to the overlay (ReportMoveShape), which shows the surface at the size it takes there.
    private (ScreenEdge Edge, bool OverTaskbar)? _dockOverride;
    private (ScreenEdge Edge, bool OverTaskbar) Dock(CompactStyle style)
    {
        if (_dockOverride is { } dragged && _moveOverlay is not null && style == _moveStyle) return dragged;
        // The notch the line opens into hangs where the line does (MainWindow.Peek.cs).
        if (style == CompactStyle.Notch && NotchFromLine) return Settings.Dock(CompactStyle.Line);
        return style == CompactStyle.Capsule && CapsuleBottomDock() is { } bottom ? bottom : Settings.Dock(style);
    }
    private void ReportMoveShape()
    {
        if (_moveOverlay is { } overlay && _dockOverride is { } dock && _frame.Edge == dock.Edge && Collapsed.Style == _moveStyle)
            overlay.Shape(dock.Edge, dock.OverTaskbar, Collapsed.Surface.Width, Collapsed.Surface.Height);
    }

    // Whether a taskbar takes part of this panel's display along an edge (the settings offer what to hang from there).
    internal bool TaskbarOn(ScreenEdge edge)
    {
        var (bounds, work, scale) = WindowsHost.MonitorScreen(MonitorHandle) ?? WindowsHost.PrimaryScreen();
        if (!(scale > 0) || !double.IsFinite(scale)) scale = 1;
        var screenWork = new DipRect((work.Left - bounds.Left) / scale, (work.Top - bounds.Top) / scale, work.Width / scale, work.Height / scale);
        return CollapsedMove.HasTaskbar(edge, bounds.Width / scale, bounds.Height / scale, screenWork);
    }

    private void EnterMoveMode()
    {
        RestoreFullWindowSize();
        _moveArmed = true; RowLayer.Check(this); _movePressed = false; _moveAway = 0; _moveStyle = EffectiveStyle;
        // A notice that shows on the island leaves it and waits for the move to end (HoldsNotices), as one that arrives meanwhile does.
        if (_noticeWindow?.Item is { } shown) { _noticeWindow.HandOver(); ShowAfterBoot(shown); }
        else if (NoticeCovering) _noticeWindow?.Abort();
        _hover.Stop(); _pointerInside = false;
        SetHoverEdge(ResizeEdges.None);
        _grips.Cursor = Cursors.SizeAll;
        _movePresses ??= new PointerPressObserver(Dispatcher, MovePressed);
        _escapeDismissal?.SetEnabled(true);
        UpdateGrips();
    }

    private void EndMoveMode()
    {
        if (!_moveArmed) return;
        _moveArmed = false; _movePressed = false; _moveAway = 0;
        _movePresses?.Dispose(); _movePresses = null;
        _escapeDismissal?.SetEnabled(HoldsEscape);
        if (_grips.IsMouseCaptured) _grips.ReleaseMouseCapture();
        _grips.Cursor = null;
        _dragHold = true; _cursorInCompact = false;
        UpdateGrips();
        // Only the final (or restored) surface should decide whether another window overlaps it.
        if (IsVisible && !_poweringOff) _host.Poll();
    }

    // Leaves move mode at once, the surface back where it was if it was being dragged.
    private void CancelMove()
    {
        var overlay = _moveOverlay;
        _moveOverlay = null;
        overlay?.Close();
        // Restore the original edge while the move still holds the window rules.
        if (_dockOverride is not null) { _dockOverride = null; if (overlay is not null) ApplySettings(); }
        EndMoveMode();
        if (overlay is not null) ShowAfterMove();
    }

    // HideBlank and a move to another edge manage the island's visibility themselves.
    private void ShowAfterMove()
    {
        if (IsVisible && !IsSuppressed && !_hiding && !_edgeArriving && !_edgeClearing) SetImmediate(HoverZone, OpacityProperty, 1d);
    }

    // The panel opened, hid, turned into another form or became a preview: move mode gives way.
    private bool MoveOvertaken => _expanded || _preview || ClickThrough || IsSuppressed || !IsVisible || _poweringOff || EffectiveStyle != _moveStyle;
    private void CheckMoveOvertaken() { if (_moveArmed && MoveOvertaken) CancelMove(); }

    // The outline the highlight follows: the island's own at rest.
    private Geometry MoveOutline(DipRect box)
    {
        var key = (box.Width, box.Height, Island.ShoulderRadius, Island.CornerRadius);
        if (_moveOutline is { } cached && (cached.Width, cached.Height, cached.Shoulder, cached.Corners) == key) return cached.Outline;
        var outline = IslandBorder.BuildOutline(box.Width, box.Height, Island.ShoulderRadius, Island.CornerRadius, 0);
        _moveOutline = (box.Width, box.Height, Island.ShoulderRadius, Island.CornerRadius, outline);
        return outline;
    }

    // From UpdateGrips: the highlight while armed, nothing while the overlay shows the surface.
    private void ShowMoveGrips()
    {
        if (_moveOverlay is not null) { _grips.Show(ResizeGripLayer.Form.None, default, 0, 0, false); return; }
        var box = IslandBox();
        _grips.ShowMove(box, MoveOutline(box), Collapsed.Style == CompactStyle.Notch, Collapsed.Style == CompactStyle.Line);
    }

    // From TrackPointer while armed: move mode ends once the pointer has stayed away long enough.
    private void TrackMove(Point cursor)
    {
        _pointerTrack.Interval = TimeSpan.FromMilliseconds(TrackNear);
        UpdateGrips();
        if (_movePressed) { _moveAway = 0; return; }
        if (NearMoveSurface(cursor, MoveSlack)) { _moveAway = 0; return; }
        if (_moveAway == 0) _moveAway = Environment.TickCount64;
        else if (Environment.TickCount64 - _moveAway >= MoveIdle) EndMoveMode();
    }

    private bool NearMoveSurface(Point screen, double slack)
    {
        var box = ScreenBounds(Island);
        if (box.IsEmpty) return false;
        box.Inflate(slack * _pixelsPerDip, slack * _pixelsPerDip);
        return box.Contains(screen);
    }

    // A press anywhere but on the surface ends move mode; the press itself goes on to wherever it was made.
    private void MovePressed(Point screen)
    {
        if (!_moveArmed || _movePressed || _moveOverlay is not null || NearMoveSurface(screen, 6)) return;
        EndMoveMode();
    }

    private void BeginMovePress()
    {
        _movePressed = true; _movePress = WindowsHost.Cursor();
        _grips.CaptureMouse();
    }

    private void MoveDrag()
    {
        var cursor = WindowsHost.Cursor();
        if (_moveOverlay is null)
        {
            if (Math.Abs(cursor.X - _movePress.X) < MoveThreshold && Math.Abs(cursor.Y - _movePress.Y) < MoveThreshold) return;
            if (MoveOvertaken) { CancelMove(); return; }
            StartMoveOverlay();
        }
        _moveOverlay?.Pointer(OnMonitor(cursor));
    }

    private void EndMovePress()
    {
        if (!_movePressed) return;
        _movePressed = false;
        if (_grips.IsMouseCaptured) _grips.ReleaseMouseCapture();
        _moveOverlay?.Release();
    }

    // The monitor the move happens on, and a screen point in DIPs from its top-left corner.
    private (Rect Bounds, double Scale) _moveMonitor;
    private Point OnMonitor(Point screen)
    {
        var (bounds, scale) = _moveMonitor;
        return new Point((screen.X - bounds.Left) / scale, (screen.Y - bounds.Top) / scale);
    }

    // The surface lifts: the overlay takes it over from the island where it is, and hides the island and the highlight once it has
    // drawn its first frame, so nothing blinks in between. It is held where it was pressed, or, lifted from the open panel, by its
    // centre, which then eases to the pointer.
    private void StartMoveOverlay(bool grabCentre = false)
    {
        var (bounds, work, scale) = WindowsHost.MonitorScreen(MonitorHandle) ?? WindowsHost.PrimaryScreen();
        if (!(scale > 0) || !double.IsFinite(scale)) scale = 1;
        _moveMonitor = (bounds, scale);
        var screenWork = new DipRect((work.Left - bounds.Left) / scale, (work.Top - bounds.Top) / scale, work.Width / scale, work.Height / scale);
        var surface = Collapsed.Surface;
        var shown = _frame.ToScreen(surface);
        var grab = grabCentre ? new Point(shown.X + shown.Width / 2, shown.Y + shown.Height / 2) : OnMonitor(_movePress);
        double otherDepth = Collapsed.Style == CompactStyle.Line ? surface.Height : CollapsedGeometry.SurfaceHeight(CompactStyle.Notch, Settings.NotchHeight, MonitorBoundsDip, WorkDip, _scale);
        // The frame starts at the line the surface hangs from, so the line's distance from it is its place in the frame.
        var start = new MoveStart(Collapsed.Style, bounds.Width / scale, bounds.Height / scale, screenWork, shown, _frame.Edge,
            Settings.Dock(Collapsed.Style).OverTaskbar, Collapsed.Style == CompactStyle.Line ? Settings.LineAnchor : Settings.NotchAnchor, surface.Width, surface.Height, otherDepth, Collapsed.Shoulder, Collapsed.BottomRadius,
            Collapsed.Style == CompactStyle.Line ? surface.Y : 0, grab);
        var overlay = new MoveOverlay(bounds, scale, start);
        PanelLook.Set(overlay, Look);
        _moveStart = start; _moveOverlay = overlay;
        overlay.Settled += place => FinishMove(overlay, place);
        overlay.DockChanged += (edge, over) =>
        {
            if (!ReferenceEquals(_moveOverlay, overlay)) return;
            _dockOverride = (edge, over);
            ApplySettings();
        };
        overlay.ContentRendered += (_, _) =>
        {
            if (!ReferenceEquals(_moveOverlay, overlay)) return;
            SetImmediate(HoverZone, OpacityProperty, 0d);
            UpdateGrips();
        };
        overlay.Show();
    }

    // The surface has settled where it was dropped: that place is saved, and the island takes over from the overlay there.
    private void FinishMove(MoveOverlay overlay, MovePlacement place)
    {
        if (!ReferenceEquals(_moveOverlay, overlay) || _moveStart is not { } start) { overlay.Close(); return; }
        _moveOverlay = null; _dockOverride = null;
        var moved = Settings.Copy();
        if (start.Style == CompactStyle.Capsule) (moved.CapsuleOffsetX, moved.CapsuleTop) = CollapsedMove.CapsulePlace(place.X, place.Y, start.Surface.Width, start.Work);
        else if (start.Style == CompactStyle.Line)
        {
            moved.LineEdge = place.Edge; moved.LineOffsetX = place.Offset;
            if (place.Anchor is { } anchor) moved.LineAnchor = anchor;
        }
        else
        {
            moved.NotchEdge = place.Edge; moved.NotchOffsetX = place.Offset;
            if (place.Anchor is { } anchor) moved.NotchAnchor = anchor;
        }
        _app.UpdateSettingsFor(Profile, moved);
        EndMoveMode();
        // A capsule dropped by the bottom or back at the top docks with another edge: the island comes in there once laid out
        // (FadeInOnNewEdge); otherwise it shows at once under the fading overlay.
        ShowAfterMove();
        overlay.FadeOut(Animates);
    }

    // The move shortcut (KeyboardMove): one step of the collapsed surface, saved like a drop. The open panel and a surface being
    // dragged or resized are left alone.
    internal void MoveFromKeyboard(int arrow)
    {
        if (_expanded || _preview || !IsVisible || IsSuppressed || _poweringOff || Resizing || _moveOverlay is not null || IslandFromLine) return;
        var style = EffectiveStyle;
        var (along, down) = KeyboardMove.Delta(arrow, style, _frame.Edge);
        double height = style switch { CompactStyle.Capsule => Settings.CapsuleHeight, CompactStyle.Line => Settings.LineThickness, _ => Settings.NotchHeight };
        var ranges = CurrentCollapsedRanges(style, Collapsed.Surface.Width / _scale, height);
        var moved = Settings.Copy();
        bool changed = false;
        // A direction the key does not move in keeps its saved value, which may lie past this monitor's limits on purpose.
        double Step(double current, double delta, double min, double max)
        {
            if (delta == 0) return current;
            double next = KeyboardMove.Next(current, delta, min, max);
            if (next != Math.Clamp(current, min, Math.Max(min, max))) changed = true;
            return next;
        }
        switch (style)
        {
            case CompactStyle.Capsule:
                moved.CapsuleOffsetX = Step(Settings.CapsuleOffsetX, along, ranges.OffsetMin, ranges.OffsetMax);
                moved.CapsuleTop = Step(Settings.CapsuleTop, down, ranges.TopMin, ranges.TopMax);
                break;
            case CompactStyle.Line: moved.LineOffsetX = Step(Settings.LineOffsetX, along, ranges.OffsetMin, ranges.OffsetMax); break;
            default: moved.NotchOffsetX = Step(Settings.NotchOffsetX, along, ranges.OffsetMin, ranges.OffsetMax); break;
        }
        // At a limit nothing moves and nothing is saved, so a key held there costs nothing.
        if (changed) _app.UpdateSettingsFor(Profile, moved);
    }

    // A double click on an end of the collapsed surface: move mode, or the auto width turned on or off (the line returns to its
    // usual length). Turned off, the surface keeps the width it shows.
    private void GripDoubleClicked(CompactStyle style)
    {
        if (Settings.GripDoubleClick == GripDoubleClick.Move && Movable(style)) { EnterMoveMode(); return; }
        var fitted = Settings.Copy();
        if (style == CompactStyle.Line) fitted.LineLength = CollapsedLimits.LineLengthDefault;
        else if (fitted.CompactAutoWidth(style)) { fitted.SetCompactWidth(style, Collapsed.Surface.Width / _scale); fitted.SetCompactAutoWidth(style, false); }
        else fitted.SetCompactAutoWidth(style, true);
        _app.UpdateSettingsFor(Profile, fitted);
    }
}
