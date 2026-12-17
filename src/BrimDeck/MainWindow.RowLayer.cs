using System.Windows;
using System.Windows.Media;

namespace BrimDeck;

public partial class MainWindow
{
    // The layer that draws the collapsed row's moving pictures outside WPF (RowLayer), made when a part first asks for it.
    private RowLayer? _rowLayer;
    internal RowLayer? RowLayerIfAny => _rowLayer;
    internal RowLayer RowLayerFor() => _rowLayer ??= new RowLayer(this);
    internal double RowLayerScale => VisualTreeHelper.GetDpi(this).DpiScaleX;
    // Whether the row stands still as a whole: collapsed and settled (SettledClip is taken back before anything moves the
    // surface), with no notice over the island, the row's own content not faded for one, no frame drawn over a part under the
    // pointer, and the island not being moved. RowLayer.Check is called where one of these changes outside an animation.
    // Open, the panel stands still in the same way: no notice over it, not dragged larger or smaller, not moved. Its opening and
    // closing and a page's arrival hold the layer off themselves (RowLayer.Hold, and the fade of what arrives: Locate). What the
    // panel draws over a piece (a menu, a card, a page leaving) is looked for each time (RowLayer.Covered).
    internal bool RowLayerOpen => _expanded
        ? PanelLayerOn && Settings.MemoryMode == BrimDeck.Core.MemoryMode.Smooth && !_islandCovered && !_moveArmed && !_poweringOff && !_booting && !_bootWaiting && !Resizing && IsVisible
        : Island.SettledClip && !_islandCovered && !_compactFaded && !_hoverFrameShown && !_moveArmed
            && !_poweringOff && !_booting && !_bootWaiting && !Resizing && IsVisible;
    // Whether the open panel's moving parts (the music page's lyric line and bars) may go to the layer too: only with
    // BRIMDECK_PANEL_LAYER=1, for measuring, and then in the smooth mode only (in the balanced and saver modes they saved about
    // one point of a core or none, and the layer's surface and bitmap cost memory while the page is open, 2026-12-14).
    // Off by default since 2026-12-15: each new lyric line was handed from WPF to the layer once it had slid into place, and
    // the two windows cannot change their pictures in the same frame. Over a surface of more than one color the line was drawn
    // by both for two frames, and the faded characters ahead of the sweep, drawn twice, lit up as if sung; handed over after
    // WPF's frame without it was shown, the line was gone for a frame in about one change in ten (frame captures of the page).
    // The user chose to give the processor time back (47.7 against 32.4 % of a core with a song playing, 2026-12-14) rather
    // than have the lyrics flicker.
    internal static readonly bool PanelLayerOn = Environment.GetEnvironmentVariable("BRIMDECK_PANEL_LAYER") == "1";
    internal bool RowLayerExpanded => _expanded;

#if MEM_BENCH
    // Which of the conditions above keep the layer closed: for the bench.
    internal string RowLayerWhy => _expanded
        ? string.Join(",", new (bool, string)[] { (!PanelLayerOn, "panel off"), (Settings.MemoryMode != BrimDeck.Core.MemoryMode.Smooth, "not smooth"), (_islandCovered, "covered"), (_moveArmed, "move"), (_poweringOff, "off"), (_booting || _bootWaiting, "boot"),
            (Resizing, "resizing"), (!IsVisible, "hidden") }.Where(x => x.Item1).Select(x => x.Item2))
        : string.Join(",", new (bool, string)[] { (!Island.SettledClip, "clip"), (_islandCovered, "covered"), (_compactFaded, "faded"),
        (_hoverFrameShown, "hover"), (_moveArmed, "move"), (_poweringOff, "off"), (_booting || _bootWaiting, "boot"), (Resizing, "resizing"), (!IsVisible, "hidden") }.Where(x => x.Item1).Select(x => x.Item2));
#endif

    // Before a picture is taken of the row as WPF draws it (the crossfade of its readings, a change of theme): what the layer
    // draws is drawn by WPF again, now, and stays there for as long as the picture is on show.
    private void RowLayerBack(double milliseconds)
    {
        RowLayer.Hold(milliseconds);
        Island.UpdateLayout();
    }
}
