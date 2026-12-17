using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using BrimDeck.Core;

namespace BrimDeck;

// The notices page shares its width between the notice in front and the list (DeckSettings.NoticeListShare). The hairline at the
// list's left edge can be dragged to give either column more of the width, within NoticeColumns' range and the columns' least
// widths; the share is saved when the drag ends, and a double-click on the line gives back the default. As the clipboard page's
// divider (MainWindow.ShelfArrange.cs), the line widens and brightens under the pointer and takes the accent while dragged.
public partial class MainWindow
{
    // While the line is dragged: the list's share it gives, and how far from the line it was taken.
    private double? _listShareDrag;
    private double _listShareGrab;
    private bool _listShareWatching;
    // The line last built and how it is drawn lit or at rest, for the end of a drag.
    private (Border Grip, Action<bool> Show)? _listDivider;

    private double ListShare => _listShareDrag ?? Settings.NoticeListShare;

    // The list's width on a page of this inner width, as the columns' star widths and least widths give it.
    private double NoticeListWidth(double total) => Math.Max(ListMinimum, Math.Min(total - FocusMinimum, total * ListShare / 100));

    private void AddNoticeColumns()
    {
        NoticesContent.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(100 - ListShare, GridUnitType.Star), MinWidth = FocusMinimum });
        NoticesContent.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(ListShare, GridUnitType.Star), MinWidth = ListMinimum });
    }

    // The list column's padding inside its hairline (ListColumn, TurnsColumn).
    private const double ListPadding = 14;

    // Laid in the list column, over its own hairline: the part that takes the pointer is 12 DIP wide, from 6 left of the hairline
    // to where the rows' fill begins, reaching out of the column's padding (a grid does not clip what lies beyond it). At rest it
    // draws nothing over the hairline.
    private Border NoticeListDivider()
    {
        var line = new Border { Width = 2, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(DividerGrip / 2, 0, 0, 0), IsHitTestVisible = false };
        var grip = new Border
        {
            Width = DividerGrip, Margin = new Thickness(-(ListPadding + 1 + DividerGrip / 2), 0, 0, 0), HorizontalAlignment = HorizontalAlignment.Left,
            Background = Brushes.Transparent, Cursor = Cursors.SizeWE, Child = line
        };
        AutomationProperties.SetName(grip, Loc.T("两栏宽度", "Column widths"));
        void Show(bool lit) => line.Background = _listShareDrag is not null ? UI.Brush(Look.Hex("accent")) : lit ? UI.Brush(Look.Hex("track")) : null;
        _listDivider = (grip, Show);
        grip.MouseEnter += (_, _) => Show(true);
        grip.MouseLeave += (_, _) => { if (_listShareDrag is null) Show(false); };
        grip.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            if (e.ClickCount == 2) { _listShareDrag = null; SaveListShare(NoticeColumns.DefaultShare); return; }
            WatchListShareDrag();
            _listShareGrab = e.GetPosition(grip).X - DividerGrip / 2;
            _listShareDrag = Settings.NoticeListShare;
            Show(true);
            // The page's grid takes the pointer, not the line: the page may be built again during the drag (new data), and the
            // new line would not have it.
            NoticesContent.CaptureMouse();
        };
        return grip;
    }

    private void WatchListShareDrag()
    {
        if (_listShareWatching) return;
        _listShareWatching = true;
        NoticesContent.MouseMove += (_, e) =>
        {
            if (_listShareDrag is null || !NoticesContent.IsMouseCaptured) return;
            e.Handled = true;
            double total = NoticesContent.ActualWidth;
            if (total <= 0 || NoticesContent.ColumnDefinitions.Count != 2) return;
            double list = total - (e.GetPosition(NoticesContent).X - _listShareGrab);
            list = Math.Clamp(list, ListMinimum, Math.Max(ListMinimum, total - FocusMinimum));
            double share = NoticeColumns.Clamp(list / total * 100);
            if (Math.Abs(share - _listShareDrag.Value) < .05) return;
            _listShareDrag = share;
            NoticesContent.ColumnDefinitions[0].Width = new GridLength(100 - share, GridUnitType.Star);
            NoticesContent.ColumnDefinitions[1].Width = new GridLength(share, GridUnitType.Star);
        };
        NoticesContent.MouseLeftButtonUp += (_, e) =>
        {
            if (_listShareDrag is null) return;
            e.Handled = true;
            NoticesContent.ReleaseMouseCapture();
        };
        // Released, or the capture taken away (another window, Esc): the share is saved where it stands.
        NoticesContent.LostMouseCapture += (_, _) =>
        {
            if (_listShareDrag is not { } share) return;
            _listShareDrag = null;
            if (_listDivider is { } divider) divider.Show(divider.Grip.IsMouseOver);
            SaveListShare(share);
            if (_expanded && !_pointerInside && !ShelfHolds) PointerChanged(false);
        };
    }

    private void SaveListShare(double share)
    {
        share = NoticeColumns.Clamp(share);
        if (Math.Abs(share - Settings.NoticeListShare) < .05)
        {
            // Back where it started: the columns go back to the saved share.
            if (NoticesContent.ColumnDefinitions.Count == 2)
            {
                NoticesContent.ColumnDefinitions[0].Width = new GridLength(100 - share, GridUnitType.Star);
                NoticesContent.ColumnDefinitions[1].Width = new GridLength(share, GridUnitType.Star);
            }
            return;
        }
        // The page already shows the new widths: it is fitted to the settings that come back rather than built again, unless
        // something on it was laid out for the old widths (the planner's editor, which may cover the list on a narrow focus; a
        // search's marks, cut to the old preview's room).
        _noticeResizeSaved = _noticeForm is null && _searchTerms.Count == 0;
        try { _app.UpdateSettingsFor(Profile, SettingsWith(s => s.NoticeListShare = share)); }
        finally { _noticeResizeSaved = false; }
    }
}
