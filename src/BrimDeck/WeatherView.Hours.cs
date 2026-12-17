using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using BrimDeck.Core;

namespace BrimDeck;

// The hours: one chart of the temperature and the chance of precipitation, one column an hour, as many hours as the width holds
// (a column at least SlotLeast wide), from a few hours before the current one (Home). Each hour has its icon at the top, its dot
// and figure on the temperature's smooth line (a soft fill under it) and its hour under the base line; the chance of precipitation
// as a bar an hour on the base line, each with its figure; the daytime a little lighter; a line at now with
// "现在" under it, the hours before it faded and the fill under the curve from it on; the sunset, the sunrise (each with its icon) and the day after midnight marked under the hours. The whole
// timeline, from today's first hour with data to the source's last, is drawn once on a strip that slides behind the chart's
// window: the arrows move it an hour with an easing, the wheel 3, a drag follows the pointer. The pointer on an hour shows that
// hour's readings. Under 220 high: a row of cells, one an hour, as many as the width holds (each at least CellLeast wide), on a
// strip of the whole timeline that the arrows and the wheel slide as the chart's.
internal sealed partial class WeatherView
{
    // The least width of an hour's column in the chart and of a cell: the hour, the icon and the figure ("24°C") fit in it with
    // room between neighbours.
    private const double SlotLeast = 42, CellLeast = 46;
    // The window's default start, which the width decides (Home); _hourShift holds this until the window is moved elsewhere, so a
    // panel made wider or narrower keeps the default start that fits it.
    private const int HourDefault = int.MinValue;
    private static int Fit(double width, double least) => Math.Max(1, (int)Math.Floor(width / least));
    // A fifth of the hours on screen before the current one: one to three.
    private static int Home(int shown) => -Math.Clamp(shown / 5, 1, 3);
    // The least height the chart is drawn in.
    private const double ChartLeast = 150;
    private static readonly Duration Slide = TimeSpan.FromMilliseconds(250);
    // Material Symbols Rounded, filled (960 units, the top at -960): wb_twilight for the sunrise, and for the sunset its half
    // disc and horizon without the rays.
    private const string SunsetIcon = "M200 -320q0-117 81.5-198.5T480-600q117 0 198.5 81.5T760-320H200ZM120 -160q-17 0-28.5-11.5T80-200q0-17 11.5-28.5T120-240h720q17 0 28.5 11.5T880-200q0 17-11.5 28.5T840-160H120Z",
        SunriseIcon = "M792 -670q11 11 11 28t-11 28l-29 29q-12 12-28.5 12T706-585q-12-12-11.5-28.5T707-642l29-29q12-11 28.5-10.5T792-670ZM480 -800q17 0 28.5 11.5T520-760v40q0 17-11.5 28.5T480-680q-17 0-28.5-11.5T440-720v-40q0-17 11.5-28.5T480-800ZM170 -672q11-11 28-11t28 11l29 29q12 12 12 28.5T255-586q-12 11-29 11t-28-12l-29-29q-11-12-10.5-28.5T170-672ZM200 -320q0-117 81.5-198.5T480-600q117 0 198.5 81.5T760-320H200ZM120 -160q-17 0-28.5-11.5T80-200q0-17 11.5-28.5T120-240h720q17 0 28.5 11.5T880-200q0 17-11.5 28.5T840-160H120Z";
    // The hour under the pointer: its line, its ring and its tip, laid over the chart.
    private Canvas? _hover;
    // Shows an hour of the window's readings as the pointer does (the README renderer's).
    internal Action<int>? HoverHour { get; private set; }

    // The window: its start in hours from the current hour; negative is earlier today.
    private int _hourShift = HourDefault;
    // What the right column's head shows for the hours: its title, the note after it, and the arrows.
    private string _hoursTitle = "", _hoursNote = "";
    private FrameworkElement? _hoursTools;
    // The hours' head as drawn (WeatherView.Pane.cs): its title, and what gives up parts of it again when the title's width changes.
    private (TextBlock Title, Action Refit)? _hoursHead;
    // Writes the title, the note and the arrows' states for a start without drawing the page again (StepHours).
    private Action<int>? _hoursStep;
    // A settle put off while the pointer is on the arrows or "现在": it runs once the pointer leaves them.
    private Action? _afterTools;
    // A drag of the chart: where the pointer went down, and what follows it and ends it.
    private (double X, Action<double> Follow, Action End)? _drag;
    // Moves the window to a start; true waits for a next step before the page is drawn again (the arrows, the wheel).
    private Action<int, bool>? _moveHours;
    // Where the window is heading: the arrows step on from there, not from where it last settled.
    private int _hourTarget = HourDefault;
    // The strip is moving (a slide, a drag, or the wait after a wheel step): the page is not drawn again meanwhile (Show), so a
    // refresh of the data or the clock does not put the window back where it last settled. It is drawn once the window settles.
    private bool _chartMoving;
    // Wheel steps smaller than a notch (a touchpad, a fine wheel), added up until they make an hour.
    private double _wheelRest;
    // After a wheel step the page waits this long for the next one before it is drawn again, so a run of steps draws it once.
    private static readonly TimeSpan SettleWait = TimeSpan.FromMilliseconds(350);
    private DispatcherTimer? _settleTimer;
    private Action? _settle;

    private void SettleLater(Action settle)
    {
        if (!_chartMoving) return;
        _settle = settle;
        if (_settleTimer is null)
        {
            _settleTimer = new DispatcherTimer { Interval = SettleWait };
            _settleTimer.Tick += (_, _) => { _settleTimer.Stop(); var action = _settle; _settle = null; action?.Invoke(); };
        }
        _settleTimer.Stop(); _settleTimer.Start();
    }

    private void StopSettle() { _settleTimer?.Stop(); _settle = null; _afterTools = null; }

    // A step of the window shows at once in the head: its day and date, the arrows that can still move it and "现在".
    private void StepHours(int to) => _hoursStep?.Invoke(to);

    // Ends a move without settling (the page hidden, another place chosen): the next Show draws the page again.
    private void DropMove()
    {
        StopSettle();
        _wheelRest = 0;
        if (!_chartMoving) return;
        _chartMoving = false;
        _drawnKey = "";
    }
    // Puts the chart's line at now where the minute has moved it.
    private Action? MoveNow;

    // The hours from yesterday's first one with data (the source's own, or recorded on this PC, WeatherHourHistory) to the source's
    // last, 72 hours ahead at most, one an hour; an hour without data inside the span stays empty and is not drawn. With outdated
    // data, from the current hour.
    private List<(HourPoint Hour, DateTime Time)> Timeline(WeatherSnapshot s, DateTimeOffset now)
    {
        var hourStart = new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0);
        var from = Unreachable(s) ? hourStart : now.Date.AddDays(-1);
        var until = hourStart.AddHours(72);
        var known = new SortedDictionary<DateTime, HourPoint>();
        foreach (var hour in s.Hours.Concat(s.Earlier))
            if (WeatherText.Local(hour.Time) is { } time && time >= from && time <= until && hour.HasData() && !known.ContainsKey(time)) known[time] = hour;
        var line = new List<(HourPoint Hour, DateTime Time)>();
        if (known.Count == 0) return line;
        var first = known.Keys.First();
        if (first > hourStart) first = hourStart;
        for (var time = first; time <= known.Keys.Last(); time = time.AddHours(1))
            line.Add((known.TryGetValue(time, out var hour) ? hour : new HourPoint { Time = time.ToString("yyyy-MM-ddTHH:mm", CultureInfo.InvariantCulture) }, time));
        return line;
    }

    private FrameworkElement Hours(WeatherSnapshot s, DateTimeOffset now, double width, double height, out int count)
    {
        var line = Timeline(s, now);
        var hourStart = new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0);
        // Cached hours that all lie before the current one: none is now, nothing is marked as now (no line, no "现在"), all are
        // past, and the window rests on the last of them as it would three hours before now.
        int found = line.FindIndex(item => item.Time == hourStart);
        bool cells = Short || height < ChartLeast;
        int shown = Fit(width, cells ? CellLeast : SlotLeast), home = Home(shown);
        int current = found >= 0 ? found : Math.Max(0, line.Count - shown - home), nowAt = found >= 0 ? found : line.Count;
        int min = -current, max = Math.Max(min, line.Count - shown - current);
        int homeAt = Math.Clamp(home, min, max);
        int shift = Math.Clamp(_hourShift == HourDefault ? home : _hourShift, min, max);
        if (_hourShift != HourDefault) _hourShift = shift;
        int start = Math.Max(0, current + shift);
        count = Math.Max(1, Math.Min(shown, line.Count - start));
        // The title: the day the window starts on, then its date. In Chinese one of 昨天 to 大后天 (the chart reaches from yesterday
        // to three days on), always followed by "12月1日 周二"; in English Yesterday, Today or Tomorrow followed by "Tue, Dec 1", and
        // further on the weekday in full followed by "Dec 3".
        (string Title, string Note) TitleAt(int at)
        {
            var day = at < line.Count ? line[at].Time.Date : now.Date;
            int dayOffset = (int)(day - now.Date).TotalDays;
            return (Loc.IsEnglish
                    ? dayOffset switch { -1 => "Yesterday", 0 => "Today", 1 => "Tomorrow", _ => day.ToString("dddd", CultureInfo.InvariantCulture) }
                    : dayOffset switch { -1 => "昨天", 0 => "今天", 1 => "明天", 2 => "后天", 3 => "大后天", _ => WeatherText.Weekday(day.DayOfWeek) },
                Loc.IsEnglish ? day.ToString(dayOffset is >= -1 and <= 1 ? "ddd, MMM d" : "MMM d", CultureInfo.InvariantCulture)
                    : $"{day.Month}月{day.Day}日 {WeatherText.Weekday(day.DayOfWeek)}");
        }
        (_hoursTitle, _hoursNote) = TitleAt(start);
        _hoursTools = null; _hoursStep = null;
        if (start >= line.Count) return Words(Loc.T("来源没有逐小时预报。", "The source gives no hourly forecast."), 12, 18, Look.Tertiary);
        Action<int>? setTools = null;
        if (min < 0 || max > 0) (_hoursTools, setTools) = HourTools(shift, min, max, homeAt);
        _hoursStep = to =>
        {
            setTools?.Invoke(to);
            // No head of the hours on the page (narrow and low): nothing more to write.
            if (_hoursHead is not { } head) return;
            var (title, note) = TitleAt(Math.Max(0, current + to));
            head.Title.Text = title;
            _restNote = note;
            if (_note is not null) _note.Text = note;
            head.Refit();
        };
        // The current hour's temperature is the left column's, so the two agree.
        var temperatures = line.Select(item => item.Hour.Temperature).ToArray();
        if (s.Temperature is { } temperature && found >= 0) temperatures[found] = temperature;
        // Too low for the chart (a narrow page with a warning above it): the cells, on a strip of the whole timeline that slides
        // behind the row's window as the chart's does. The arrows and the wheel slide it and write the head again; the rest of the
        // page stays as it is.
        if (cells)
        {
            var (row, slideCells) = Cells(s, line, temperatures, nowAt, start, shown, width, height >= CellsHeight(true), height >= CellsHeight(false));
            int at = _hourTarget = shift;
            void MoveCells(int to)
            {
                to = Math.Clamp(to, min, max);
                if (to == at) { _wheelRest = 0; return; }
                // The page as drawn takes the new start, so that the next Show does not draw it all again for it.
                bool drawn = _drawnKey == ShownKey();
                at = _hourTarget = to;
                _hourShift = to == homeAt ? HourDefault : to;
                slideCells(current + to);
                StepHours(to);
                if (drawn) _drawnKey = ShownKey();
            }
            if (min < 0 || max > 0)
                row.MouseWheel += (_, e) => { e.Handled = true; if (WheelHours(e.Delta) is var step and not 0) MoveCells(at + step); };
            _moveHours = (to, _) => MoveCells(to);
            return row;
        }
        var (chart, slideTo, settleWindow, offset) = Chart(s, line, temperatures, nowAt, start, shown, now, width, height);
        // The window settles on a whole hour: edge labels, hidden items and marks update in place (unless something else changed
        // while moving, in which case the page is drawn again).
        int target = _hourTarget = shift;
        void Settle(int to)
        {
            // A move dropped meanwhile (the page hidden, another place chosen) leaves the window where the page puts it.
            if (!_chartMoving) return;
            StopSettle();
            bool stale = _drawnKey != ShownKey();
            // Only defer while hovering tools if a full rebuild is needed (otherwise buttons stay intact in place).
            if (stale && _hoursTools is { IsMouseOver: true }) { _afterTools = () => SettleLater(() => Settle(to)); return; }
            _chartMoving = false; _wheelRest = 0;
            _hourShift = to == homeAt ? HourDefault : to;
            if (stale) { Show(force: true); return; }
            settleWindow(Math.Max(0, current + to));
            _drawnKey = ShownKey();
        }
        // The wheel waits for its next step before the page is drawn again; the arrows and a drag settle as the slide ends.
        void Move(int to, bool wait)
        {
            to = Math.Clamp(to, min, max);
            if (to == target) { _wheelRest = 0; return; }
            target = _hourTarget = to;
            _chartMoving = true; StopSettle();
            StepHours(to);
            slideTo(current + to, true, wait ? () => SettleLater(() => Settle(to)) : () => Settle(to));
        }
        _moveHours = Move;
        if (min < 0 || max > 0)
        {
            chart.MouseWheel += (_, e) =>
            {
                e.Handled = true;
                if (WheelHours(e.Delta) is var step and not 0) Move(target + step, true);
            };
            chart.MouseLeftButtonDown += (_, e) =>
            {
                double from = offset(), slot = width / shown;
                _chartMoving = true; StopSettle(); _wheelRest = 0;
                _drag = (e.GetPosition(this).X,
                    x => slideTo(Math.Clamp(from - x / slot, current + min, current + max), false, null),
                    () =>
                    {
                        int to = Math.Clamp((int)Math.Round(offset()) - current, min, max);
                        target = _hourTarget = to;
                        StepHours(to);
                        slideTo(current + to, true, () => Settle(to));
                    });
                CaptureMouse(); e.Handled = true;
            };
        }
        return chart;
    }

    // The whole hours a wheel step moves the window: a notch of 120 is three hours; finer steps add up to whole hours.
    private int WheelHours(int delta)
    {
        double hours = -delta / 120.0 * 3;
        if (Math.Sign(hours) != Math.Sign(_wheelRest)) _wheelRest = 0;
        _wheelRest += hours;
        int step = (int)Math.Truncate(_wheelRest);
        _wheelRest -= step;
        return step;
    }

    // A drag moves the strip with the pointer; at its end the window eases to the nearest hour.
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_drag is not { } drag || !IsMouseCaptured) return;
        drag.Follow(e.GetPosition(this).X - drag.X);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_drag is not { } drag) return;
        _drag = null;
        if (IsMouseCaptured) ReleaseMouseCapture();
        drag.End();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (_drag is not { } drag) return;
        _drag = null;
        drag.End();
    }

    // The arrows after the title, an hour a step (a run of clicks draws the page once, after it), the one at its end faded, and
    // "现在", which slides back to the default place and is faded there: 24 high, in the switch's fill and corners, level with it. The arrows' tips open above them, off the icons.
    // Set gives them the states of another start, as a step does before the page is drawn again.
    private (FrameworkElement Tools, Action<int> Set) HourTools(int shift, int min, int max, int home)
    {
        // Transparent: the pointer between the buttons, or on a disabled one, is still on the tools.
        var tools = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 0, 0), Background = Brushes.Transparent };
        var earlier = IconButton(BackIcon, Loc.T("向前 1 小时", "1 hour earlier"), () => _moveHours?.Invoke(_hourTarget - 1, true));
        var later = IconButton(NextIcon, Loc.T("向后 1 小时", "1 hour later"), () => _moveHours?.Invoke(_hourTarget + 1, true));
        foreach (var button in new[] { earlier, later })
        {
            ToolTipService.SetPlacement(button, PlacementMode.Top);
            ToolTipService.SetVerticalOffset(button, -4);
            tools.Children.Add(button);
        }
        // As the switch's segments that are not chosen: the words in the second color, the first under the pointer, over the
        // switch's own see-through fill; the chosen segment's fill while pressed. At the default place it is faded and still.
        bool away = false;
        var words = Text(Loc.T("现在", "Now"), 12, Look.Secondary);
        words.HorizontalAlignment = HorizontalAlignment.Center;
        var face = new Border { Height = 24, CornerRadius = new CornerRadius(Look.Corner(8)), Padding = new Thickness(10, 0, 10, 0), Background = UI.Brush(Look.Hex("switchFill")), Child = words };
        var back = AgendaDraw.Bare(face, Loc.T("回到现在", "Back to now"), () => { if (away) _moveHours?.Invoke(home, false); }, (over, down) =>
        {
            if (!away) return;
            face.Background = UI.Brush(down ? Look.FillSelected : Look.Hex("switchFill"));
            words.Text.Foreground = UI.Brush(over || down ? Look.Primary : Look.Secondary);
        });
        back.Margin = new Thickness(6, 0, 0, 0);
        back.VerticalAlignment = VerticalAlignment.Center;
        tools.Children.Add(back);
        void Set(int at)
        {
            earlier.IsEnabled = at > min;
            later.IsEnabled = at < max;
            away = at != home;
            back.IsEnabled = away;
            back.Opacity = away ? 1 : .4;
            if (!away) { face.Background = UI.Brush(Look.Hex("switchFill")); words.Text.Foreground = UI.Brush(Look.Secondary); }
        }
        Set(shift);
        // The pointer has left the arrows and "现在": a settle put off meanwhile runs now.
        tools.MouseLeave += (_, _) => { var then = _afterTools; _afterTools = null; then?.Invoke(); };
        return (tools, Set);
    }

    // ---- Cells ----

    // The cells' height with and without the line of the chance of precipitation.
    private static double CellsHeight(bool chances) => 14 + 26 + 18 + (chances ? 14 : 0);

    // Lower than the cells with their icons: the hour and the temperature only.
    // One cell an hour, as many as the width holds in the row's window, on a strip of the whole timeline; what slides the strip to
    // a start in hours of the timeline, eased over a quarter of a second. The window's background takes the wheel between the cells.
    private (FrameworkElement Row, Action<int> SlideTo) Cells(WeatherSnapshot s, List<(HourPoint Hour, DateTime Time)> hours, double?[] temperatures, int nowAt,
        int start, int shown, double width, bool chances = true, bool icons = true)
    {
        double slot = width / shown;
        var shift = new TranslateTransform(-start * slot, 0);
        var strip = new Canvas { Width = slot * hours.Count, RenderTransform = shift, IsHitTestVisible = false };
        double tallest = 0;
        for (int i = 0; i < hours.Count; i++)
        {
            var (hour, time) = hours[i];
            bool now = i == nowAt, past = i < nowAt;
            var cell = new StackPanel { Width = slot };
            var label = Words(now ? Loc.T("现在", "Now") : WeatherText.Hour(time.Hour), 10.5, 14, now ? Look.Primary : past ? Look.Tertiary : Look.Secondary, now ? FontWeights.SemiBold : null);
            label.TextAlignment = TextAlignment.Center;
            cell.Children.Add(label);
            if (icons && hour.Code is { } code)
                cell.Children.Add(new WeatherIcon(WeatherIcons.For(code, Daytime(s, time)), Inks, 20) { Margin = new Thickness(0, 4, 0, 2), HorizontalAlignment = HorizontalAlignment.Center, Opacity = past ? .5 : 1 });
            else if (!icons) cell.Children.Add(new Border { Height = 2 });
            var figure = Words(Degree(temperatures[i]), 13, 18, past ? Look.Secondary : Look.Primary, FontWeights.SemiBold);
            figure.TextAlignment = TextAlignment.Center;
            cell.Children.Add(figure);
            if (chances)
            {
                var chance = Words(hour.RainProb >= 30 ? WeatherText.Percent(hour.RainProb.Value) : "", 10.5, 14, Look.Accent);
                chance.TextAlignment = TextAlignment.Center; chance.Opacity = past ? .5 : 1;
                cell.Children.Add(chance);
            }
            cell.Measure(new Size(slot, double.PositiveInfinity));
            tallest = Math.Max(tallest, cell.DesiredSize.Height);
            Add(strip, cell, i * slot, 0);
        }
        strip.Height = tallest;
        // The hours outside the window are cut at its edges; above and below, nothing is.
        var window = new Canvas { Width = width, Height = tallest, Background = Brushes.Transparent, VerticalAlignment = VerticalAlignment.Top };
        var cellsClip = new RectangleGeometry(new Rect(0, -40, width, tallest + 80));
        cellsClip.Freeze();
        window.Clip = cellsClip;
        BrowserLabel.SkipClipped(window);
        window.Children.Add(strip);
        void SlideTo(int to)
        {
            double x = -to * slot;
            if (!_app.Settings.Animations) { shift.BeginAnimation(TranslateTransform.XProperty, null); shift.X = x; BrowserLabel.RefreshClipped(strip); return; }
            // From wherever a slide still running has the strip.
            var anim = new DoubleAnimation(x, Slide) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
            anim.Completed += (_, _) => BrowserLabel.RefreshClipped(strip);
            double travel = x - shift.X;
            shift.BeginAnimation(TranslateTransform.XProperty, anim, HandoffBehavior.SnapshotAndReplace);
            BrowserLabel.RefreshClipped(strip, travel);
        }
        return (window, SlideTo);
    }

    // Whether a time lies between its day's sunrise and sunset; without them, from 6:00 to 18:00.
    private static bool Daytime(WeatherSnapshot s, DateTime time)
    {
        var (rise, set) = Sun(s, time.Date);
        var middle = time.AddMinutes(30);
        return rise is { } r && set is { } t ? middle >= r && middle < t : time.Hour is >= 6 and < 18;
    }

    // ---- The chart ----

    // The chart's window over the strip of the whole timeline; what moves the strip (to a start in hours of the timeline, eased or
    // not, then what follows), settles the window in place, and reads where it starts now.
    private (FrameworkElement Chart, Action<double, bool, Action?> SlideTo, Action<int> SettleWindow, Func<double> Offset) Chart(WeatherSnapshot s, List<(HourPoint Hour, DateTime Time)> hours,
        double?[] temperatures, int nowAt, int start, int shown, DateTimeOffset now, double width, double height)
    {
        int winStart = start, winLast = Math.Min(hours.Count, start + shown) - 1;
        double slot = width / shown, length = slot * hours.Count;
        var window = new Canvas { Width = width, Height = height, Background = Brushes.Transparent, VerticalAlignment = VerticalAlignment.Top };
        // The hours outside the window are cut at its edges; above and below, nothing is.
        var winClip = new RectangleGeometry(new Rect(0, -40, width, height + 80));
        winClip.Freeze();
        window.Clip = winClip;
        BrowserLabel.SkipClipped(window);
        var shift = new TranslateTransform(-start * slot, 0);
        var canvas = new Canvas { Width = length, Height = height, RenderTransform = shift, IsHitTestVisible = false };
        window.Children.Add(canvas);
        double X(double index) => (index + .5) * slot;
        bool small = height < 170;
        double icon = small ? 18 : 20;
        // The bars' base line 42 above the foot (204 of 246): the hours under it at 6, the sun's marks at 24.
        double bandTop = icon + (small ? 8 : 20), baseline = height - (small ? 36 : 42);
        double band = Math.Max(0, baseline - bandTop);
        var first = hours[0].Time;
        double At(DateTime time) => X((time - first).TotalHours);
        // The hours before now are faded: their curve, dots, figures, icons and bars.
        bool Past(int i) => i < nowAt;
        const double faded = .45;
        bool InWindow(int i) => i >= winStart && i < winStart + shown;

        // The daytime, a little lighter: from each sunrise to its sunset.
        var light = UI.Brush(AgendaDraw.Tint(Look.Primary, .045));
        var end = first.AddHours(hours.Count);
        for (var date = first.Date.AddDays(-1); date <= end.Date; date = date.AddDays(1))
        {
            var (rise, set) = Sun(s, date);
            if (rise is not { } r || set is not { } t) continue;
            double left = Math.Max(0, r <= first ? 0 : At(r)), right = Math.Min(length, t >= end ? length : At(t));
            if (right <= left) continue;
            Add(canvas, new Rectangle { Width = right - left, Height = band, Fill = light }, left, bandTop);
        }
        // The day changes at midnight: a faint line from the top of the band.
        var marks = new List<(double X, string? Icon, string Words, string Time)>();
        for (int i = 1; i < hours.Count; i++)
            if (hours[i].Time.Hour == 0)
            {
                double x = i * slot;
                Add(canvas, new Rectangle { Width = 1, Height = band, Fill = UI.Brush(AgendaDraw.Tint(Look.Primary, .12)) }, x - .5, bandTop);
                marks.Add((x, null, WeatherText.Weekday(hours[i].Time.DayOfWeek), ""));
            }
        for (var date = first.Date; date <= end.Date; date = date.AddDays(1))
        {
            var (rise, set) = Sun(s, date);
            if (set is { } t && t > first && t < end) marks.Add((At(t), SunsetIcon, Loc.T("日落", "Sunset"), WeatherText.Clock(t)));
            if (rise is { } r && r > first && r < end) marks.Add((At(r), SunriseIcon, Loc.T("日出", "Sunrise"), WeatherText.Clock(r)));
        }
        Add(canvas, new Rectangle { Width = length, Height = 1, Fill = UI.Brush(AgendaDraw.Tint(Look.Primary, .16)) }, 0, baseline - .5);

        // The chance of precipitation: one bar an hour, each with its figure above it.
        double barMax = Math.Min(36, band * .25);
        var chances = hours.Select(item => item.Hour.RainProb).ToArray();
        bool hasAnyChanceData = chances.Any(chance => chance is not null);
        for (int i = 0; i < chances.Length; i++)
        {
            if (chances[i] is not { } p || p <= 0) continue;
            double h = Math.Max(2, Math.Round(barMax * Math.Min(100, p) / 100));
            var bar = new Border { Width = Math.Max(2, slot - 8), Height = h, Background = UI.Brush(Look.Accent), CornerRadius = new CornerRadius(1.5, 1.5, 0, 0), Opacity = Past(i) ? faded : 1 };
            Add(canvas, bar, X(i) - bar.Width / 2, baseline - h);
            // "100%" is narrower than the least column (SlotLeast), so a figure centred on its hour stays in its column.
            var figure = Words(WeatherText.Percent(Math.Min(100, p)), 10.5, 14, Look.Accent);
            figure.Opacity = Past(i) ? faded : 1;
            figure.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Add(canvas, figure, X(i) - figure.DesiredSize.Width / 2, baseline - h - 16);
        }
        // The temperature's band: above the bars and their figures (the tallest bar's figure with 6 to spare).
        // Without the chance of precipitation from the source, the temperature takes the room the bars would have.
        double reserve = hasAnyChanceData ? Math.Max(Math.Min(62, band * .42), barMax + 22) : Math.Min(12, band * .1);
        double top = bandTop + 14, bottom = Math.Max(top + 8, baseline - reserve);
        TextBlock? noRain = null;
        void UpdateNoRain()
        {
            if (!hasAnyChanceData || reserve < 40) return;
            bool dry = true;
            for (int i = winStart; i < Math.Min(hours.Count, winStart + shown); i++)
            {
                if ((chances[i] is { } p && p > 0) || WeatherSummary.Wet(hours[i].Hour)) { dry = false; break; }
            }
            if (dry && noRain is null)
            {
                noRain = Words(Loc.T("这段时间内无降水", "No rain in this time"), 11, 14, Look.Tertiary);
                noRain.Width = width; noRain.TextAlignment = TextAlignment.Center; noRain.IsHitTestVisible = false;
                Add(window, noRain, 0, baseline - 26);
            }
            if (noRain is not null) noRain.Visibility = dry ? Visibility.Visible : Visibility.Collapsed;
        }
        UpdateNoRain();

        // The temperature: smoothed first where the source gives whole degrees only; one scale for the whole timeline, so the strip
        // slides without the curve changing its shape.
        var points = Smooth(temperatures);
        var known = points.Where(value => value is not null).Select(value => value!.Value).ToArray();
        double high = known.Length > 0 ? known.Max() : 0, low = known.Length > 0 ? known.Min() : 0;
        double Y(double value) => high - low < .01 ? (top + bottom) / 2 : top + (high - value) / (high - low) * (bottom - top);
        double ringY(int index) => points[index] is { } value ? Y(value) : double.NaN;
        // The curve before now at 40 % and without the fill under it; from now on with it.
        var primary = (Color)ColorConverter.ConvertFromString(Look.Primary);
        List<Point> Curve(Func<int, bool> take) { var list = new List<Point>(); for (int i = 0; i < points.Length; i++) if (take(i) && points[i] is { } value) list.Add(new Point(X(i), Y(value))); return list; }
        // The curve's lines, which a see-through surface cuts away round the points and the ring under the pointer (CutCurve).
        var lines = new List<Path>();
        var before = Curve(i => i <= nowAt);
        if (before.Count >= 2)
        {
            var beforePath = SmoothPath(before);
            beforePath.Freeze();
            var line = new Path { Data = beforePath, Stroke = UI.Brush(Look.Primary), StrokeThickness = 1.75, StrokeLineJoin = PenLineJoin.Round, Opacity = .4 };
            lines.Add(line);
            canvas.Children.Add(line);
        }
        var curve = Curve(i => i >= nowAt);
        // The fill starts at the line at now, not at the current hour's point, and moves with it (MoveNow).
        RectangleGeometry? fillFrom = null;
        Rect FillRect(double x) => new(x, 0, Math.Max(0, length - x), height);
        if (curve.Count >= 2)
        {
            var path = SmoothPath(curve);
            var area = path.Clone();
            path.Freeze();
            var figure = area.Figures[0];
            figure.Segments.Add(new LineSegment(new Point(curve[^1].X, bottom + 18), false));
            figure.Segments.Add(new LineSegment(new Point(curve[0].X, bottom + 18), false));
            figure.IsClosed = true;
            area.Freeze();
            var fill = new LinearGradientBrush(Color.FromArgb((byte)(primary.A * .16), primary.R, primary.G, primary.B), Color.FromArgb(0, primary.R, primary.G, primary.B), 90);
            fill.MappingMode = BrushMappingMode.RelativeToBoundingBox;
            fill.Freeze();
            var under = new Path { Data = area, Fill = fill };
            if (nowAt >= 0 && nowAt < hours.Count) under.Clip = fillFrom = new RectangleGeometry(FillRect(At(now.DateTime)));
            canvas.Children.Add(under);
            var line = new Path { Data = path, Stroke = UI.Brush(Look.Primary), StrokeThickness = 1.75, StrokeLineJoin = PenLineJoin.Round };
            lines.Add(line);
            canvas.Children.Add(line);
        }
        // A line at now, with "现在" under it among the marks under the hours (nowMark).
        MoveNow = null;
        Action<double>? nowMark = null;
        bool hasNow = nowAt >= 0 && nowAt < hours.Count;
        var nowInk = UI.Brush(AgendaDraw.Tint(Look.Primary, .5));
        if (hasNow)
        {
            // Moved with the clock within the hour (MoveNow), without drawing the chart again.
            var nowLine = new Rectangle { Width = 1, Height = band, Fill = nowInk };
            Add(canvas, nowLine, At(now.DateTime) - .5, bandTop);
            MoveNow = () =>
            {
                double x = At(Now(s).DateTime);
                Canvas.SetLeft(nowLine, x - .5);
                if (fillFrom is not null) fillFrom.Rect = FillRect(x);
                nowMark?.Invoke(x);
            };
        }
        var surface = UI.Brush(Look.Hex("surface"));
        // The points stand clear of the curve by an outline of the surface's color, and the ring under the pointer is filled with it.
        // Over a see-through surface that color would show as dark rounds: there the curve is cut away round them instead.
        bool clear = Look.Translucent;
        var holes = new GeometryGroup();
        Geometry? baseClip = null;
        void CutCurve(Point? ring)
        {
            if (!clear || baseClip is null) return;
            Geometry clip = baseClip;
            if (ring is { } at)
            {
                var ringHole = new EllipseGeometry(at, 4.5, 4.5);
                ringHole.Freeze();
                clip = new CombinedGeometry(GeometryCombineMode.Exclude, baseClip, ringHole);
                clip.Freeze();
            }
            foreach (var line in lines) line.Clip = clip;
        }
        // What lies outside the window where it rests is drawn hidden, and shown while the strip slides, so that it slides in with
        // the curve: at rest one outside would show a cut piece at the window's edge.
        var hourItems = new List<(int Index, UIElement Element)>();
        var clampedLabels = new List<(int Index, FrameworkElement Element, double Width)>();
        void PutHour(int index, UIElement element, double x, double y, bool rest)
        {
            if (!rest) element.Visibility = Visibility.Hidden;
            hourItems.Add((index, element));
            Add(canvas, element, x, y);
        }
        // Words centred on an hour, kept inside the window's edges where it rests (those outside it, centred).
        double ClampX(double w, double x, bool rest)
        {
            double left = winStart * slot;
            return rest ? Math.Clamp(x - w / 2, left, Math.Max(left, left + width - w)) : x - w / 2;
        }
        double MeasureClamp(int index, FrameworkElement words, double x, bool rest)
        {
            words.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double w = words.DesiredSize.Width;
            clampedLabels.Add((index, words, w));
            return ClampX(w, x, rest);
        }
        for (int i = 0; i < hours.Count; i++)
        {
            bool rest = InWindow(i);
            if (temperatures[i] is { } value && !double.IsNaN(ringY(i)))
            {
                double y = ringY(i);
                double whole = small ? 6 : 6.5;
                var dot = new Ellipse { Width = whole, Height = whole, Fill = UI.Brush(Past(i) ? Look.Secondary : Look.Primary), Stroke = surface, StrokeThickness = 1.5 };
                if (clear)
                {
                    // The point as large as it shows inside its outline, and the curve cut away where the outline was.
                    dot.Stroke = null; dot.Width = dot.Height = whole - 3;
                    holes.Children.Add(new EllipseGeometry(new Point(X(i), y), whole / 2, whole / 2));
                }
                PutHour(i, dot, X(i) - dot.Width / 2, y - dot.Height / 2, rest);
                var degree = Words(Degree(value), small ? 11.5 : 12, 16, Past(i) ? Look.Tertiary : Look.Primary);
                // Above the curve where the figure lies: the highest of this hour's point and its neighbours', which a figure
                // with its unit reaches over.
                double over = y;
                foreach (int j in new[] { i - 1, i + 1 }) if (j >= 0 && j < points.Length && !double.IsNaN(ringY(j))) over = Math.Min(over, (y + ringY(j)) / 2);
                PutHour(i, degree, MeasureClamp(i, degree, X(i), rest), Math.Min(y, over + 2) - 23, rest);
            }
            if (hours[i].Hour.Code is { } code)
                PutHour(i, new WeatherIcon(WeatherIcons.For(code, Daytime(s, hours[i].Time)), Inks, icon) { Opacity = Past(i) ? .5 : 1 }, X(i) - icon / 2, 0, rest);
            var label = Words(WeatherText.Hour(hours[i].Time.Hour), 10.5, 14, Past(i) ? Look.Tertiary : Look.Secondary);
            PutHour(i, label, MeasureClamp(i, label, X(i), rest), baseline + (small ? 4 : 6), rest);
        }
        if (clear)
        {
            holes.Freeze();
            var cover = new RectangleGeometry(new Rect(-length, -height, 3 * length, 3 * height));
            cover.Freeze();
            baseClip = new CombinedGeometry(GeometryCombineMode.Exclude, cover, holes);
            baseClip.Freeze();
        }
        CutCurve(null);
        // The marks under the hours: the sunrise with its icon in the sun's color, the sunset with its own in the moon's, their words
        // in the second color and the time in the first, after a line in the icon's color; the day in the second color after a gray
        // line. A mark that would run past the window's right edge where it rests is written before its line.
        double markTop = baseline + (small ? 20 : 24);
        string sunInk = Inks.Hex(WeatherInk.Sun), moonInk = Inks.Hex(WeatherInk.Moon);
        var dayLine = UI.Brush(AgendaDraw.Tint(Look.Primary, .4));
        // The marks whose line lies in the window where it rests; then, hidden until the strip slides, those outside it, each
        // written after its line. A mark that would run into one before it is left out.
        bool Resting(double x) => x - winStart * slot >= 0 && x - winStart * slot <= width;
        void Side(Border label, double x, double room, bool leftOf)
        {
            label.BorderThickness = leftOf ? new Thickness(0, 0, 1, 0) : new Thickness(1, 0, 0, 0);
            label.Padding = leftOf ? new Thickness(0, 0, 5, 0) : new Thickness(5, 0, 0, 0);
            Canvas.SetLeft(label, leftOf ? x + .5 - room : x - .5);
        }
        // A mark's line and words: the sunrise and the sunset with their icon, words and time, the day with its name alone.
        (Rectangle Tick, Border Label, FrameworkElement? Named, FrameworkElement? Clock) Build(string? glyph, string words, string time)
        {
            string ink = glyph == SunsetIcon ? moonInk : sunInk;
            var row = new StackPanel { Orientation = Orientation.Horizontal, Height = 14 };
            FrameworkElement? named = null, clock = null;
            if (glyph is not null)
            {
                // 14 in the symbol's own square, so both horizons lie at one height.
                var geom = StateIconCache.GetOrAdd(glyph, static d => { var g = Geometry.Parse(d); g.Freeze(); return g; });
                var shape = new Path { Data = geom, Fill = UI.Brush(ink), RenderTransform = Shift960 };
                // Placed by its square, not its ink (the alignment check knows it by the tag): the sunset's ink lies lower than the
                // sunrise's, on the same horizon.
                var mark = new Viewbox { Width = 14, Height = 14, Child = new Canvas { Width = 960, Height = 960, Children = { shape } }, VerticalAlignment = VerticalAlignment.Center, Tag = "horizon" };
                mark.Margin = new Thickness(0, 0, 4, 0);
                row.Children.Add(mark);
                row.Children.Add(named = Text(words, 11, Look.Secondary));
                clock = Text(time, 11, Look.Primary);
                clock.Margin = new Thickness(4, 0, 0, 0);
                row.Children.Add(clock);
            }
            else row.Children.Add(Text(words, 10.5, Look.Secondary));
            var label = new Border { Height = 14, Child = row, BorderBrush = glyph is null ? dayLine : UI.Brush(AgendaDraw.Tint(ink, .7)) };
            return (new Rectangle { Width = 1, Height = 4, Fill = UI.Brush(glyph is null ? Look.Tertiary : ink) }, label, named, clock);
        }
        // A label's room, measured again each time: a measure with the same room otherwise keeps the size it had before the words
        // were taken out or put back.
        static double Room(Border label)
        {
            label.Child?.InvalidateMeasure(); label.InvalidateMeasure();
            label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            return label.DesiredSize.Width + 6;
        }

        // "现在" under the line at now, after a line in the now line's color; where it rests, written before its line once that
        // would run past the window's right edge.
        Rectangle? nowTick = null; Border? nowLabel = null;
        double nowRoom = 0, nowX = At(now.DateTime);
        if (hasNow)
        {
            nowLabel = new Border { Height = 14, Child = Text(Loc.T("现在", "Now"), 11, Look.Primary), BorderBrush = nowInk };
            nowRoom = Room(nowLabel);
            nowTick = new Rectangle { Width = 1, Height = 4, Fill = nowInk };
            Add(canvas, nowTick, nowX - .5, baseline);
            Add(canvas, nowLabel, nowX - .5, markTop);
        }

        // Build all marks once in X order so settling the window in place re-runs only layout, not visual creation.
        var allMarks = new List<(double X, Rectangle Tick, Border Label, FrameworkElement? Named, FrameworkElement? Clock, double Full, double Bare)>();
        foreach (var (x, glyph, words, time) in marks.OrderBy(mark => mark.X))
        {
            var (tick, label, named, clock) = Build(glyph, words, time);
            double full = Room(label), bare = full;
            if (named is not null)
            {
                named.Visibility = Visibility.Collapsed; clock!.Margin = new Thickness();
                bare = Room(label);
                named.Visibility = Visibility.Visible; clock.Margin = new Thickness(4, 0, 0, 0);
            }
            Add(canvas, tick, x - .5, baseline);
            Add(canvas, label, x - .5, markTop);
            allMarks.Add((x, tick, label, named, clock, full, bare));
        }
        var resting = new List<(double X, Rectangle Tick, Border Label, FrameworkElement? Named, FrameworkElement? Clock, double Full, double Bare)>();
        var outsideMarks = new List<UIElement>();
        var spans = new List<(double From, double To)>();
        var plan = new (bool Shown, bool Bare, bool LeftOf)[allMarks.Count];
        var trial = new (bool Shown, bool Bare, bool LeftOf)[allMarks.Count];
        int Plan(double at, bool nowLeft, (bool Shown, bool Bare, bool LeftOf)[] into)
        {
            (double From, double To)? held = nowLabel is null || !Resting(at) ? null : nowLeft ? (at - nowRoom, at) : (at, at + nowRoom);
            bool Held(double a, double b) => held is { } h && a < h.To + 6 && b + 6 > h.From;
            double taken = double.NegativeInfinity, edge = winStart * slot;
            int left = 0;
            for (int i = 0; i < resting.Count; i++)
            {
                var (x, _, _, named, _, full, bareRoom) = resting[i];
                bool leftOf = x - edge + full > width, bare = false;
                double from = leftOf ? x - full : x, to = leftOf ? x : x + full;
                if (Held(from, to))
                    foreach (var (withoutWords, onLeft) in new[] { (false, true), (true, false), (true, true) })
                    {
                        if (withoutWords && named is null) break;
                        double room = withoutWords ? bareRoom : full, f = onLeft ? x - room : x, t = onLeft ? x : x + room;
                        if (f < edge || t > edge + width || Held(f, t)) continue;
                        (leftOf, bare, from, to) = (onLeft, withoutWords, f, t);
                        break;
                    }
                bool shown = !(from < taken + 6 || Held(from, to));
                into[i] = (shown, bare, leftOf);
                if (shown) taken = to; else left++;
            }
            return left;
        }
        // "现在" after its line, or before it where that leaves fewer marks out (a sunrise or sunset just after now); then each
        // element is set once.
        void Lay(double at)
        {
            resting.Clear();
            outsideMarks.Clear();
            foreach (var mark in allMarks)
                if (Resting(mark.X)) resting.Add(mark);
            bool nowRest = hasNow && Resting(at);
            double turn = nowRest ? winStart * slot + width - nowRoom : double.PositiveInfinity;
            bool nowLeft = at > turn;
            int left = Plan(at, nowLeft, plan);
            if (left > 0 && !nowLeft && nowRest && nowLabel is not null && at - nowRoom >= winStart * slot && Plan(at, true, trial) < left)
            {
                nowLeft = true;
                (plan, trial) = (trial, plan);
            }
            spans.Clear();
            if (nowTick is not null && nowLabel is not null)
            {
                Canvas.SetLeft(nowTick, at - .5);
                Side(nowLabel, at, nowRoom, nowRest && nowLeft);
                nowTick.Visibility = nowLabel.Visibility = nowRest ? Visibility.Visible : Visibility.Hidden;
                if (nowRest) spans.Add(nowLeft ? (at - nowRoom, at) : (at, at + nowRoom));
                else { outsideMarks.Add(nowTick); outsideMarks.Add(nowLabel); }
            }
            for (int i = 0; i < resting.Count; i++)
            {
                var (x, tick, label, named, clock, full, bareRoom) = resting[i];
                var (shown, bare, leftOf) = plan[i];
                tick.Visibility = label.Visibility = shown ? Visibility.Visible : Visibility.Hidden;
                if (!shown) continue;
                if (named is not null)
                {
                    named.Visibility = bare ? Visibility.Collapsed : Visibility.Visible;
                    clock!.Margin = bare ? new Thickness() : new Thickness(4, 0, 0, 0);
                }
                double room = bare ? bareRoom : full;
                Side(label, x, room, leftOf);
                spans.Add(leftOf ? (x - room, x) : (x, x + room));
            }
            foreach (var (x, tick, label, named, clock, full, _) in allMarks)
            {
                if (Resting(x)) continue;
                tick.Visibility = label.Visibility = Visibility.Hidden;
                if (spans.Any(span => x < span.To + 6 && x + full + 6 > span.From)) continue;
                if (named is not null) { named.Visibility = Visibility.Visible; clock!.Margin = new Thickness(4, 0, 0, 0); }
                spans.Add((x, x + full));
                Side(label, x, full, false);
                outsideMarks.Add(tick);
                outsideMarks.Add(label);
            }
        }
        Lay(nowX);
        nowMark = Lay;

        void SettleWindow(int newStart)
        {
            winStart = newStart;
            winLast = Math.Min(hours.Count, winStart + shown) - 1;
            foreach (var (index, element) in hourItems)
                element.Visibility = InWindow(index) ? Visibility.Visible : Visibility.Hidden;
            foreach (var (index, element, w) in clampedLabels)
                Canvas.SetLeft(element, ClampX(w, X(index), InWindow(index)));
            UpdateNoRain();
            Lay(At(Now(s).DateTime));
        }

        // The hour under the pointer, over the window: its line, its ring on the curve and its tip under the icons, within the
        // chart's width.
        var hover = _hover = new Canvas { IsHitTestVisible = false, Width = width, Height = height };
        window.Children.Add(hover);
        window.MouseMove += (_, e) => { if (_drag is null) Point(Math.Clamp((int)Math.Floor((e.GetPosition(window).X - shift.X) / slot), winStart, winLast)); };
        HoverHour = index => Point(Math.Clamp(winStart + index, winStart, winLast));
        void Point(int i)
        {
            if (hover.Tag is int shown && shown == i) return;
            hover.Tag = i;
            hover.Children.Clear();
            double x = X(i) + shift.X;
            Add(hover, new Rectangle { Width = 1, Height = Math.Max(0, baseline - bandTop - 8), Fill = UI.Brush(AgendaDraw.Tint(Look.Primary, .4)) }, x - .5, bandTop + 8);
            if (!double.IsNaN(ringY(i)))
            {
                var ring = new Ellipse { Width = 9, Height = 9, Fill = clear ? null : surface, Stroke = UI.Brush(Look.Primary), StrokeThickness = 2 };
                Add(hover, ring, x - 4.5, ringY(i) - 4.5);
                CutCurve(new Point(X(i), ringY(i)));
            }
            else CutCurve(null);
            var tip = HourTip(s, hours[i].Hour, hours[i].Time, temperatures[i], width);
            tip.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double w = tip.DesiredSize.Width;
            // To the right of the line, or to its left where it would run past the right edge; never past either edge.
            double left = x + 8.5 + w <= width ? x + 8.5 : x - 8.5 - w;
            Add(hover, tip, Math.Clamp(left, 0, Math.Max(0, width - w)), icon + 6);
        }
        window.MouseLeave += (_, _) => { hover.Children.Clear(); hover.Tag = null; CutCurve(null); };
        System.Windows.Automation.AutomationProperties.SetName(window, Loc.T("逐小时的气温与降水概率", "Hourly temperature and chance of precipitation"));

        // Moving the strip: eased over a quarter of a second to a whole hour, or straight to where a drag has it.
        AnimationClock? running = null;
        void SlideTo(double to, bool eased, Action? then)
        {
            hover.Children.Clear(); hover.Tag = null; CutCurve(null);
            foreach (var (index, element) in hourItems) if (!InWindow(index)) element.Visibility = Visibility.Visible;
            foreach (var element in outsideMarks) element.Visibility = Visibility.Visible;
            double x = -to * slot;
            if (!eased || !_app.Settings.Animations)
            {
                shift.BeginAnimation(TranslateTransform.XProperty, null);
                shift.X = x;
                BrowserLabel.RefreshClipped(canvas);
                then?.Invoke();
                return;
            }
            var animation = new DoubleAnimation(x, Slide) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
            var clock = animation.CreateClock();
            running = clock;
            clock.Completed += (_, _) =>
            {
                if (!ReferenceEquals(running, clock)) return;
                running = null;
                shift.ApplyAnimationClock(TranslateTransform.XProperty, null);
                shift.X = x;
                BrowserLabel.RefreshClipped(canvas);
                then?.Invoke();
            };
            double travel = x - shift.X;
            shift.ApplyAnimationClock(TranslateTransform.XProperty, clock, HandoffBehavior.SnapshotAndReplace);
            BrowserLabel.RefreshClipped(canvas, travel);
        }
        return (window, SlideTo, SettleWindow, () => -shift.X / slot);
    }

    private static void Add(Canvas canvas, UIElement element, double x, double y)
    {
        Canvas.SetLeft(element, x); Canvas.SetTop(element, y);
        canvas.Children.Add(element);
    }

    // Whole degrees from the source make steps; a light average of each hour with its neighbours rounds them off.
    private static double?[] Smooth(double?[] values)
    {
        var known = values.Where(value => value is not null).Select(value => value!.Value).ToArray();
        if (known.Length < 3 || known.Any(value => Math.Abs(value - Math.Round(value)) > .001)) return values;
        var smooth = new double?[values.Length];
        for (int i = 0; i < values.Length; i++)
        {
            if (values[i] is not { } value) continue;
            double before = i > 0 && values[i - 1] is { } b ? b : value, after = i + 1 < values.Length && values[i + 1] is { } a ? a : value;
            smooth[i] = i == 0 ? value : (before + 2 * value + after) / 4;
        }
        return smooth;
    }

    // A smooth line through the points (a monotone cubic: no overshoot between two hours).
    private static PathGeometry SmoothPath(List<Point> points)
    {
        int n = points.Count;
        var slopes = new double[n];
        var d = new double[n - 1];
        for (int i = 0; i < n - 1; i++) d[i] = (points[i + 1].Y - points[i].Y) / (points[i + 1].X - points[i].X);
        slopes[0] = d[0]; slopes[n - 1] = d[n - 2];
        for (int i = 1; i < n - 1; i++) slopes[i] = d[i - 1] * d[i] <= 0 ? 0 : (d[i - 1] + d[i]) / 2;
        for (int i = 0; i < n - 1; i++)
        {
            if (Math.Abs(d[i]) < 1e-9) { slopes[i] = slopes[i + 1] = 0; continue; }
            double a = slopes[i] / d[i], b = slopes[i + 1] / d[i], h = a * a + b * b;
            if (h > 9) { double t = 3 / Math.Sqrt(h); slopes[i] = t * a * d[i]; slopes[i + 1] = t * b * d[i]; }
        }
        var figure = new PathFigure { StartPoint = points[0], IsFilled = true };
        for (int i = 0; i < n - 1; i++)
        {
            double dx = (points[i + 1].X - points[i].X) / 3;
            figure.Segments.Add(new BezierSegment(new Point(points[i].X + dx, points[i].Y + slopes[i] * dx), new Point(points[i + 1].X - dx, points[i + 1].Y - slopes[i + 1] * dx), points[i + 1], true));
        }
        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        return geometry;
    }

    // The tip of an hour: "16时  小雨 11°C  降水概率 80%  东北风 4 级  空气 优", and the humidity and amount where the source gives them.
    private FrameworkElement HourTip(WeatherSnapshot s, HourPoint hour, DateTime time, double? temperature, double room)
    {
        var line = new BrowserLabel { FontFamily = UI.PanelFont, FontSize = 11.5, Foreground = UI.Brush(Look.Primary), TextWrapping = TextWrapping.NoWrap };
        Typography.SetNumeralAlignment(line, FontNumeralAlignment.Tabular);
        string hourLabel = WeatherText.Hour(time.Hour);
        line.Inlines.Add(new Run(hourLabel) { FontWeight = FontWeights.SemiBold });
        var main = new List<string>();
        if (hour.Code is { } code) main.Add(WeatherText.Condition(code, Daytime(s, time)));
        if (temperature is not null) main.Add(Degree(temperature));
        string mainText = main.Count > 0 ? "　" + string.Join(" ", main) : "";
        if (mainText.Length > 0) line.Inlines.Add(new Run(mainText));
        var rest = new List<string>();
        if (hour.RainProb is { } chance) rest.Add(Loc.T("降水概率 ", "Chance of precipitation ") + WeatherText.Percent(chance));
        if (WeatherText.Wind(hour.WindKmh, null, hour.WindDirDeg, null, Prefs.Wind, wind: true) is { } wind) rest.Add(wind);
        if (hour.Aqi is { } aqi) rest.Add(Loc.T("空气 ", "Air ") + WeatherText.AirLevel(aqi));
        if (hour.Humidity is { } humidity) rest.Add(Loc.T("湿度 ", "Humidity ") + WeatherText.Percent(humidity));
        if (hour.PrecipMm is { } amount && amount > 0) rest.Add(amount.ToString("0.#", CultureInfo.InvariantCulture) + " mm");
        // Estimate fit using lightweight text widths first so WeatherInkText builds geometry once instead of in a loop.
        double used = 18 + AgendaDraw.Width(hourLabel, 11.5, FontWeights.SemiBold) + (mainText.Length > 0 ? AgendaDraw.Width(mainText, 11.5) : 0);
        int keep = 0;
        while (keep < rest.Count)
        {
            double part = AgendaDraw.Width("　" + rest[keep], 11.5);
            if (used + part > room) break;
            used += part;
            keep++;
        }
        if (keep < rest.Count) rest.RemoveRange(keep, rest.Count - keep);
        // Readings that would not fit in the chart's width are left out from the end.
        // 24 high, the words centred in it by their ink.
        var tip = new Border { Background = UI.Brush(Look.Glass("tooltip")), BorderBrush = UI.Brush(Look.Hex("tooltipBorder")), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(Look.Corner(6)), Padding = new Thickness(8, 0, 8, 0), Height = 24, Child = new WeatherInkText(line) };
        Run? extra = null;
        while (true)
        {
            if (extra is not null) line.Inlines.Remove(extra);
            extra = rest.Count > 0 ? new Run("　" + string.Join("　", rest)) { Foreground = UI.Brush(Look.Secondary) } : null;
            if (extra is not null) line.Inlines.Add(extra);
            tip.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            if (tip.DesiredSize.Width <= room || rest.Count == 0) break;
            rest.RemoveAt(rest.Count - 1);
        }
        return tip;
    }
}
