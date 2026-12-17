using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace BrimDeck;

// Three clicks on the open panel's clock ask for a release of memory, which waits for the panels to collapse (App.ReleaseMemoryNow),
// and an open panel shows no notice. So the clock gives way to a mark for a moment, in the clock's own colour: a cleaning brush when
// the release is owed, a timer when it was turned down because one ran moments ago. Both are Lucide's (brush-cleaning, timer) on
// their 24 unit box. The mark is narrower than the time, so the page switch beside the clock keeps its place.
public partial class MainWindow
{
    private static readonly Geometry CleaningBrushMark = FrozenGeometry(
        "M 16,22 L 15,18 M 8,22 L 9,18 " +
        "M 19,14 A 1,1 0 0 0 20,13 V 12 A 2,2 0 0 0 18,10 H 15 A 1,1 0 0 1 14,9 V 4 A 2,2 0 0 0 10,4 V 9 A 1,1 0 0 1 9,10 H 6 A 2,2 0 0 0 4,12 V 13 A 1,1 0 0 0 5,14 " +
        "M 19,14 H 5 L 3.027,20.767 A 1,1 0 0 0 4,22 H 20 A 1,1 0 0 0 20.973,20.767 Z");
    private static readonly Geometry TimerMark = FrozenGeometry(
        "M 10,2 H 14 M 12,14 L 15,11 M 4,14 A 8,8 0 1 0 20,14 A 8,8 0 1 0 4,14");
    private static readonly TimeSpan MemoryMarkHold = TimeSpan.FromSeconds(2);
    private Viewbox? _memoryMark;
    private Path? _memoryMarkLines;
    private DispatcherTimer? _memoryMarkEnd;

    private void ShowMemoryMark(bool asked)
    {
        if (_memoryMark is null || _memoryMarkLines is null)
        {
            _memoryMarkLines = new Path { StrokeThickness = 1.65, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round };
            _memoryMark = new Viewbox
            {
                Width = 16, Height = 16, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false, Opacity = 0, Child = new Canvas { Width = 24, Height = 24, Children = { _memoryMarkLines } }
            };
            // It stands where the clock stands, and a page that hides the clock hides it too.
            _memoryMark.SetBinding(VisibilityProperty, new Binding(nameof(Visibility)) { Source = ClockLabel });
            Toolbar.Children.Insert(Toolbar.Children.IndexOf(ClockLabel) + 1, _memoryMark);
            _memoryMarkEnd = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher) { Interval = MemoryMarkHold };
            _memoryMarkEnd.Tick += (_, _) => { _memoryMarkEnd.Stop(); SwapClockAndMark(markShown: false); };
        }
        _memoryMarkLines.Data = asked ? CleaningBrushMark : TimerMark;
        _memoryMarkLines.Stroke = UI.Brush(Look.Tertiary);
        SwapClockAndMark(markShown: true);
        _memoryMarkEnd!.Stop(); _memoryMarkEnd.Start();
    }

    private void SwapClockAndMark(bool markShown)
    {
        if (_memoryMark is null) return;
        bool animate = _expanded && Soft.At(this);
        Soft.Glide(ClockLabel, OpacityProperty, markShown ? 0 : 1, animate, Soft.Quick);
        Soft.Glide(_memoryMark, OpacityProperty, markShown ? 1 : 0, animate, Soft.Quick);
    }
}
