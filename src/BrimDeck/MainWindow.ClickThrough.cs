using System.Windows;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using BrimDeck.Core;

namespace BrimDeck;

// Mouse pass-through (DeckSettings.ClickThrough, or a window rule's WindowBehavior.PassThrough while it applies), plus momentary
// hold from the hotkey (App.HoldPassThrough). The window lets
// every click through to the window beneath (WS_EX_TRANSPARENT) and hovering does not open the panel; only the shortcuts do.
// Open, the panel takes clicks only with ClickThroughPanel on, and then closes by the usual rules once the pointer has been
// inside. Otherwise it ignores the pointer and stays open until a shortcut closes it. A hold always forces clicks through,
// even when ClickThroughPanel is on. A panel opened by a shortcut takes the keyboard and Esc only with ClickThroughKeyboard
// on, so that a game keeps its keys. A preview from the settings window behaves as usual.
public partial class MainWindow
{
    private bool _passingClicks, _passingAround;

    internal bool ClickThrough => (Settings.ClickThrough || _app.HoldPassThrough || ContextPassesThrough) && !_preview;
    // A window rule chose pass-through for what this panel's display shows now (WindowBehavior.PassThrough).
    private bool ContextPassesThrough => Settings.Behavior(_context, _host.App.Name, _host.App.Path, _host.BackgroundKind) == WindowBehavior.PassThrough;
    // The open panel neither takes clicks nor closes when the pointer leaves.
    private bool PanelIgnoresPointer => ClickThrough && _expanded && (!Settings.ClickThroughPanel || _app.HoldPassThrough);
    // Whether a panel opened by a shortcut takes the keyboard (PanelKeyboard) and Esc.
    private bool PanelTakesKeyboard => !ClickThrough || (Settings.ClickThroughKeyboard && !_app.HoldPassThrough);
    // Esc is held while the panel is open and takes the keyboard, and in move mode.
    private bool HoldsEscape => _expanded && !_preview && PanelTakesKeyboard || _moveArmed;
    // A watched Esc for temporary pass-through (App.HoldKeyDown) is left to the panel while EscapeDismissal holds it.
    internal bool ReservesEscape => HoldsEscape;

    // From TrackPointer: true while the pointer is to be ignored. Whatever hovering had started is dropped, and the checks slow
    // down, as nothing they find is used.
    private bool IgnorePointer()
    {
        if (!(ClickThrough && !_expanded || PanelIgnoresPointer)) return false;
        _hover.Stop(); _leave.Stop();
        _pointerInside = false; _cursorInCompact = false;
        SetHoverEdge(ResizeEdges.None);
        _pointerTrack.Interval = TimeSpan.FromMilliseconds(TrackFar);
        return true;
    }

    // From SetExpanded: the window lets clicks through while pass-through is on, unless the open panel takes them.
    // Turned on while the panel is open, a panel that may not take the keyboard gives back what it holds.
    private void ApplyClickThrough()
    {
        if (!PanelTakesKeyboard) ReleaseKeyboard(giveBack: true);
        _escapeDismissal?.SetEnabled(HoldsEscape);
        if (_expanded) _passingAround = false;
        UpdatePassing();
        UpdatePointerTracking();
    }

    // Pass-through turned on or off without laying the panel out again: a switch in the settings (DeckRefresh.ClickThrough),
    // which does not rebuild the compact row, or a hold. LayoutExpansion hides the hover strip while pass-through is on, so a
    // click near the edge falls to the window beneath; the strip is placed again here as LayoutExpansion places it.
    internal void ClickThroughChanged()
    {
        ApplyClickThrough();
        PlaceHoverStrip(_expanded, !_expanded && CollapsedNow().Style == CompactStyle.Line);
    }

    // From TrackPointer: collapsed, the window lets clicks through while the pointer is outside the surface's pointer area. The
    // shadow around the surface is drawn in this layered window, and Windows lets clicks through only fully transparent pixels,
    // so the faint shadow below the capsule would otherwise take clicks meant for the window beneath.
    private void PassAroundSurface(bool on)
    {
        if (on == _passingAround) return;
        _passingAround = on;
        UpdatePassing();
    }

    private void UpdatePassing()
    {
        bool passing = ClickThrough && !(_expanded && Settings.ClickThroughPanel && !_app.HoldPassThrough) || _passingAround;
        if (passing == _passingClicks) return;
        var handle = Handle;
        if (handle == IntPtr.Zero) return;
        long style = GetWindowLongPtr(handle, ExStyle).ToInt64();
        SetWindowLongPtr(handle, ExStyle, new IntPtr(passing ? style | Transparent : style & ~Transparent));
        _passingClicks = passing;
    }

    // Hold pass-through started or ended: drop a pending hover expand and refresh the window style.
    internal void RefreshHoldPassThrough()
    {
        if (_app.HoldPassThrough)
        {
            _hover.Stop(); _leave.Stop();
            _pointerInside = false; _cursorInCompact = false;
            SetHoverEdge(ResizeEdges.None);
        }
        ClickThroughChanged();
    }

    private const int ExStyle = -20;
    private const long Transparent = 0x20; // WS_EX_TRANSPARENT
    [DllImport("user32", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr window, int index);
    [DllImport("user32", EntryPoint = "SetWindowLongPtrW")] private static extern IntPtr SetWindowLongPtr(IntPtr window, int index, IntPtr value);
}
