using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using BrimDeck.Core;

namespace BrimDeck;

// The window a data move shows while BrimDeck is closed (DataMover): its steps, done ones ticked, the copy's progress, and
// Cancel until the data has switched over. Its methods may be called from any thread.
internal sealed class DataMoveWindow : ControlDialog, IDataMoveView
{
    private readonly Dictionary<DataMoveStep, (System.Windows.Shapes.Path Mark, TextBlock Text)> _steps = [];
    // The bar fills the first of the track's two columns; their shares follow the progress.
    private readonly Border _bar = new() { Height = 6, CornerRadius = new CornerRadius(3) };
    private readonly Grid _track = new() { Height = 6, Margin = new Thickness(0, 8, 0, 0) };
    private readonly ColumnDefinition _done = new() { Width = new GridLength(0, GridUnitType.Star) }, _left = new() { Width = new GridLength(1, GridUnitType.Star) };
    private readonly TextBlock _count;
    private readonly Button _cancel;
    private int _files; private long _bytes;
    private bool _finished;
    public event Action? CancelRequested;

    public DataMoveWindow(SettingsTheme theme) : base(theme, Loc.T("正在迁移数据", "Moving the data"))
    {
        ShowInTaskbar = true; Topmost = false;
        var list = new StackPanel { Margin = new Thickness(0, 18, 0, 0) };
        foreach (var (step, text) in new[]
        {
            (DataMoveStep.Closing, Loc.T("关闭 BrimDeck", "Close BrimDeck")),
            (DataMoveStep.Copying, Loc.T("复制文件", "Copy the files")),
            (DataMoveStep.Checking, Loc.T("逐个核对文件", "Check every file")),
            (DataMoveStep.Switching, Loc.T("切换到新位置", "Switch to the new place")),
            (DataMoveStep.Deleting, Loc.T("删除原位置的文件", "Delete the files from the old place")),
            (DataMoveStep.Opening, Loc.T("重新打开 BrimDeck", "Open BrimDeck again")),
        })
        {
            var row = new DockPanel { Margin = new Thickness(0, list.Children.Count == 0 ? 0 : 10, 0, 0) };
            var mark = new System.Windows.Shapes.Path { Width = 14, Height = 14, Margin = new Thickness(0, 3, 10, 0), VerticalAlignment = VerticalAlignment.Top, StrokeThickness = 1.5,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round };
            DockPanel.SetDock(mark, Dock.Left); row.Children.Add(mark);
            var label = Text(text, 13, Palette.Secondary);
            var column = new StackPanel(); column.Children.Add(label);
            if (step == DataMoveStep.Copying)
            {
                _track.Background = UI.Brush(Palette.Divider);
                _track.ColumnDefinitions.Add(_done); _track.ColumnDefinitions.Add(_left);
                _bar.Background = UI.Brush(Palette.Accent);
                _track.Children.Add(_bar); _track.Visibility = Visibility.Collapsed; column.Children.Add(_track);
            }
            row.Children.Add(column);
            list.Children.Add(row);
            _steps[step] = (mark, label);
        }
        _count = Text("", 12, Palette.Secondary); _count.Margin = new Thickness(24, 6, 0, 0); _count.Visibility = Visibility.Collapsed;
        list.Children.Insert(2, _count);
        AutomationProperties.SetLiveSetting(_count, AutomationLiveSetting.Polite);
        Body.Children.Add(list);
        Add(Loc.T("迁移期间 BrimDeck 处于关闭状态，剪贴板记录、通知和日程不会保存。请不要拔出目标磁盘。取消后，数据保留在原位置，已复制的文件会删除。",
            "BrimDeck stays closed while the data moves, so the clipboard history, notices and planner are not saved. Keep the target drive plugged in. If you cancel, the data stays where it was and the copied files are deleted."), 18, 12);
        _cancel = new Button { Content = Loc.T("取消", "Cancel"), Style = (Style)FindResource("ControlDialogButton"), HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 20, 0, 0) };
        _cancel.Click += (_, _) => RequestCancel();
        Body.Children.Add(_cancel);
        Content = new Border { Background = UI.Brush(Palette.Surface), Padding = new Thickness(28, 24, 28, 24), Child = Body };
        Show(DataMoveStep.Closing);
        // The window closes when the move ends; closing it before asks to cancel.
        Closing += (_, e) => { if (_finished) return; e.Cancel = true; RequestCancel(); };
    }

    private void RequestCancel()
    {
        if (!_cancel.IsEnabled) return;
        _cancel.IsEnabled = false; _cancel.Content = Loc.T("正在取消…", "Cancelling…");
        CancelRequested?.Invoke();
    }

    public new void Close() { _finished = true; base.Close(); }

    public void Step(DataMoveStep step) => Dispatcher.BeginInvoke(() => Show(step));
    public void NoCancel() => Dispatcher.BeginInvoke(() => { if (_cancel.IsEnabled) _cancel.IsEnabled = false; });
    public void Total(int files, long bytes) => Dispatcher.BeginInvoke(() => { _files = files; _bytes = bytes; _track.Visibility = Visibility.Visible; Progress(0, 0, true); });
    public void Progress(int done, long bytes) => Dispatcher.BeginInvoke(() => Progress(done, bytes, true));

    private void Progress(int done, long bytes, bool _)
    {
        _count.Visibility = Visibility.Visible;
        _count.Text = Loc.T($"{done:N0} / {_files:N0} 个文件，{Size(bytes)} / {Size(_bytes)}", $"{done:N0} of {_files:N0} files, {Size(bytes)} of {Size(_bytes)}");
        double share = _bytes > 0 ? (double)bytes / _bytes : _files > 0 ? (double)done / _files : 1;
        share = Math.Max(0, Math.Min(1, share));
        _done.Width = new GridLength(share, GridUnitType.Star); _left.Width = new GridLength(1 - share, GridUnitType.Star);
    }

    public static string Size(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):0.#} MB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):0.##} GB",
    };

    private void Show(DataMoveStep step)
    {
        foreach (var (each, (mark, text)) in _steps)
        {
            if (each < step)
            {
                mark.Data = Geometry.Parse("M 3,7.2 L 5.6,9.8 L 11,4.4"); mark.Stroke = UI.Brush(Palette.Positive); mark.Fill = null;
                text.Foreground = UI.Brush(Palette.Primary); text.FontWeight = FontWeights.Normal;
            }
            else if (each == step)
            {
                mark.Data = Geometry.Parse("M 7,1.8 A 5.2,5.2 0 1 1 6.99,1.8 M 7,4.8 A 2.2,2.2 0 1 1 6.99,4.8 Z"); mark.Stroke = UI.Brush(Palette.Accent); mark.Fill = null;
                text.Foreground = UI.Brush(Palette.Primary); text.FontWeight = FontWeights.SemiBold;
            }
            else
            {
                mark.Data = Geometry.Parse("M 7,1.8 A 5.2,5.2 0 1 1 6.99,1.8"); mark.Stroke = UI.Brush(Palette.Tertiary); mark.Fill = null;
                text.Foreground = UI.Brush(Palette.Secondary); text.FontWeight = FontWeights.Normal;
            }
        }
        if (step > DataMoveStep.Copying) _count.Visibility = _count.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }
}
