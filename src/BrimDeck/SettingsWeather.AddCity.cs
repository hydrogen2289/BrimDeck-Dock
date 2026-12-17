using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using BrimDeck.Core;
namespace BrimDeck;

// The window that adds a city (dev notes, 11.1): the search box, and under it the places found. The places whose names answer
// the words come one to a row (the name, the levels above it, what it is), the first chosen from the start with "Enter" beside
// it; under a line, the level below the first, three to a line. A click or Enter adds the place, the arrow keys move the choice.
// No sentence explains any of it.
public sealed partial class SettingsWindow
{
    private const double AddCityListHeight = 340, AddCityRow = 50, AddCityCell = 30;

    private void ShowAddCity() => ShowAddCity(false);

    // select: the city added becomes the one the panel shows (the panel's first-use "选择城市"; not the page's own "添加城市").
    private void ShowAddCity(bool select)
    {
        if (FrontDialog()) return;
        _addCitySelects = select;
        var shell = SyncDialog(Loc.T("添加城市", "Add city"), 520);
        _addCity = shell.Window;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_app.Lifetime.Token);
        shell.Window.Closed += (_, _) => { stop.Cancel(); _addCity = null; };
        var box = FillAddCity(shell.Body, shell.Window.Close, stop.Token);
        shell.Window.Loaded += (_, _) => box.Focus();
        shell.Window.ShowModal();
    }

    private bool _addCitySelects;

    // A window of the settings' own that is open over them (adding a city, a key, a mailbox): brought to the front, with the settings
    // under it, when the settings are opened again from the panel or the tray. Whether there was one.
    internal bool FrontDialog()
    {
        if (OwnedWindows.OfType<Window>().LastOrDefault(window => window.IsVisible) is not { } open) return false;
        if (open.WindowState == WindowState.Minimized) open.WindowState = WindowState.Normal;
        open.Activate();
        return true;
    }

    // The window's body. typed and found: words already typed with what was found for them (the README renderer's scenes),
    // searched for nothing.
    private TextBox FillAddCity(StackPanel body, Action close, CancellationToken stop, string typed = "", PlaceAnswer? found = null)
    {
        var box = new TextBox { Style = (Style)FindResource("SettingsField"), Height = 34, Padding = new Thickness(30, 0, 30, 1.8), VerticalContentAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(box, Loc.T("搜索城市", "Search for a city"));
        // The magnifier, 14 across, 10 in from the field's edge.
        var glass = new Path { Data = Geometry.Parse("M 6.4,0.6 A 5.8,5.8 0 1 1 6.39,0.6 Z M 10.6,10.6 L 13.2,13.2"), Width = 14, Height = 14, Stretch = Stretch.None,
            Stroke = UI.Brush(TextTertiary), StrokeThickness = 1.2, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0), IsHitTestVisible = false };
        var turn = new RotateTransform();
        var spinner = new Path { Data = Geometry.Parse("M 8,1.6 A 6.4,6.4 0 1 1 1.6,8"), Stroke = (Brush)FindResource("SettingsAccent"), StrokeThickness = 2, StrokeStartLineCap = PenLineCap.Round,
            Width = 16, Height = 16, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0),
            IsHitTestVisible = false, Visibility = Visibility.Collapsed, RenderTransformOrigin = new Point(.5, .5), RenderTransform = turn };
        body.Children.Add(new Grid { Children = { box, glass, spinner } });

        // The rows reach 8 past the field on each side, their words 8 in from their rounded fill. The list keeps its height, so the
        // window does not change size as the results come; what does not fit scrolls, fading at the bottom while there is more.
        var list = new StackPanel();
        var results = new ScrollViewer { Style = (Style)FindResource("SettingsScrollViewer"), Content = list, Height = AddCityListHeight, Focusable = false, Margin = new Thickness(-8, 10, -8, 0),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        NoticeFade.Foot(results, 28);
        body.Children.Add(results);

        var state = WeatherData.Load(() => S);
        var choices = new List<(Place Place, Action<bool> Choose, FrameworkElement Face)>();
        int rowCount = 0, chosen = -1;
        bool composing = false;
        void Searching(bool on)
        {
            spinner.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            if (on && Soft.Enabled) turn.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(750)) { RepeatBehavior = RepeatBehavior.Forever });
            else { turn.BeginAnimation(RotateTransform.AngleProperty, null); turn.Angle = 0; }
        }
        void Message(string text)
        {
            list.Children.Clear(); choices.Clear(); rowCount = 0; chosen = -1;
            var words = TextLine(text, 12, TextSecondary); words.Margin = new Thickness(8, 8, 8, 0); words.TextWrapping = TextWrapping.Wrap;
            list.Children.Add(words);
        }
        // A city of a province's list has China Weather's name until it is added ("哈尔滨"): it is the saved city of its number
        // and name ("哈尔滨市 · 黑龙江省 · 中国").
        bool Saved(Place place)
        {
            string name = place.ToCity().Name;
            return state.Cities.Any(city => string.Equals(city.Name, name, StringComparison.OrdinalIgnoreCase)
                || place is { Kind: PlaceKind.City, Latitude: null, Code.Length: 9 } && city.LocationId == place.Code && city.Name.StartsWith(place.Name, StringComparison.Ordinal));
        }
        // A province is not added: its cities are.
        bool Addable(Place place) => place.Kind != PlaceKind.Province && !Saved(place);
        bool full = state.Cities.Count >= DeckSettings.MaxWeatherCities;
        string fullNote = Loc.T($"最多保存 {DeckSettings.MaxWeatherCities} 个城市，请先删除一个。", $"At most {DeckSettings.MaxWeatherCities} cities can be saved. Remove one first.");

        void Show(PlaceAnswer answer)
        {
            if (answer.Unavailable) { Message(Loc.T("搜索暂时不可用", "Search is unavailable for now")); return; }
            if (answer.Results.Places.Count == 0) { Message(Loc.T("没有找到这个地点", "No place of this name was found")); return; }
            list.Children.Clear(); choices.Clear(); chosen = -1;
            foreach (var place in answer.Results.Places) list.Children.Add(Row(place));
            rowCount = choices.Count;
            if (answer.Results.Below.Count > 0)
            {
                list.Children.Add(new Border { Height = 1, Margin = new Thickness(8), Background = UI.Brush(Divider) });
                var grid = new Grid();
                for (int column = 0; column < 5; column++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = column % 2 == 1 ? new GridLength(4) : new GridLength(1, GridUnitType.Star) });
                for (int i = 0; i < answer.Results.Below.Count; i++)
                {
                    if (i % 3 == 0) grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(AddCityCell) });
                    var cell = Cell(answer.Results.Below[i]);
                    Grid.SetRow(cell, i / 3); Grid.SetColumn(cell, i % 3 * 2);
                    grid.Children.Add(cell);
                }
                list.Children.Add(grid);
            }
            // The first place that can be added is chosen from the start.
            int first = choices.FindIndex(choice => Addable(choice.Place));
            Choose(full ? -1 : first);
            results.ScrollToTop();
        }

        // A place that answers the words: its name and the levels above it, and at the right what it is (abroad its country), or
        // "已添加". The chosen one has "Enter" after that. A province is shown but not chosen; its cities are under the line.
        FrameworkElement Row(Place place)
        {
            bool saved = place.Kind != PlaceKind.Province && Saved(place);
            var grid = new Grid { Height = AddCityRow };
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var name = TextLine(place.Name, 13, TextPrimary, FontWeights.SemiBold);
            var above = place.AboveLine.Length > 0 ? TextLine(place.AboveLine, 11.5, TextTertiary) : null;
            grid.Children.Add(TwoLines(name, above));
            var kind = new WeatherInkText(TextLine(saved ? Loc.T("已添加", "Added") : KindName(place), 11.5, TextTertiary)) { Margin = new Thickness(10, 0, 0, 0) };
            Grid.SetColumn(kind, 1); grid.Children.Add(kind);
            var enter = EnterKey();
            enter.Margin = new Thickness(10, 0, 0, 0); enter.Visibility = Visibility.Collapsed;
            Grid.SetColumn(enter, 2); grid.Children.Add(enter);
            var face = Face(grid, place, new Thickness(8, 0, 8, 0));
            AutomationProperties.SetName(face, (saved ? Loc.T("已添加 ", "Added ") : "") + place.Name + (place.AboveLine.Length > 0 ? "，" + place.AboveLine : ""));
            choices.Add((place, on => enter.Visibility = on ? Visibility.Visible : Visibility.Collapsed, face));
            return face;
        }

        // A place of the level below: its name only, which says what it is ("临平区", "五常街道").
        FrameworkElement Cell(Place place)
        {
            bool saved = Saved(place);
            var words = TextLine(place.Name, 13, saved ? TextTertiary : TextPrimary); words.TextTrimming = TextTrimming.CharacterEllipsis;
            var face = Face(new WeatherInkText(words) { Height = AddCityCell }, place, new Thickness(8, 0, 8, 0));
            AutomationProperties.SetName(face, (saved ? Loc.T("已添加 ", "Added ") : "") + place.Name);
            if (saved) face.ToolTip = Loc.T("已添加", "Added");
            choices.Add((place, _ => { }, face));
            return face;
        }

        // The rounded fill under the pointer and under the chosen place; a click adds it.
        Border Face(FrameworkElement content, Place place, Thickness padding)
        {
            var face = new Border { Child = content, Padding = padding, CornerRadius = new CornerRadius(6), Background = Brushes.Transparent };
            if (!Addable(place)) return face;
            if (full) { face.Opacity = .5; face.ToolTip = fullNote; return face; }
            face.Cursor = Cursors.Hand;
            face.MouseEnter += (_, _) => Paint(face, true);
            face.MouseLeave += (_, _) => Paint(face, false);
            face.MouseLeftButtonUp += (_, _) => _ = Add(place);
            return face;
        }
        void Paint(Border face, bool hover)
        {
            bool on = hover || chosen >= 0 && chosen < choices.Count && ReferenceEquals(choices[chosen].Face, face);
            if (on) face.SetResourceReference(Border.BackgroundProperty, "SettingsFillHover"); else face.Background = Brushes.Transparent;
        }
        void Choose(int index)
        {
            int before = chosen;
            chosen = index;
            if (before >= 0 && before < choices.Count) { choices[before].Choose(false); Paint((Border)choices[before].Face, choices[before].Face.IsMouseOver); }
            if (index < 0 || index >= choices.Count) return;
            choices[index].Choose(true);
            Paint((Border)choices[index].Face, true);
            choices[index].Face.BringIntoView();
        }

        async Task Add(Place place)
        {
            if (!Addable(place) || state.Cities.Count >= DeckSettings.MaxWeatherCities) return;
            Place? ready = place;
            if (place.Latitude is null)
            {
                // A city of a province, or a town whose county was not among the places found: its position (and a town's
                // county and city) come first.
                Searching(true);
                try { ready = await PlaceFinder.Shared.ResolveAsync(place, stop); }
                catch (OperationCanceledException) { return; }
                finally { if (!stop.IsCancellationRequested) Searching(false); }
                if (stop.IsCancellationRequested) return;
                if (ready is null) { Message(Loc.T("暂时无法添加这个地点", "This place cannot be added for now")); return; }
            }
            if (!Addable(ready) || state.Cities.Count >= DeckSettings.MaxWeatherCities) return;
            state.Cities.Add(ready.ToCity());
            if (_addCitySelects) state.Selected = state.Cities.Count - 1;
            _app.QueueSave();
            foreach (var deck in _app.Decks) deck.WeatherSelectionChanged();
            _fillWeatherCities?.Invoke();
            close();
        }

        // Up and down move the choice: a row at a time, and in the level below a line of three at a time, past the places already
        // added; Enter adds it.
        int Step(int from, bool down) => down
            ? from < 0 ? 0 : from < rowCount ? from + 1 : from + 3 < choices.Count ? from + 3 : from
            : from < 0 ? 0 : from <= rowCount ? from - 1 : from - 3 >= rowCount ? from - 3 : rowCount - 1;
        box.PreviewKeyDown += (_, e) =>
        {
            // A key the input method does not take: no composition is going on.
            if (e.Key != Key.ImeProcessed) composing = false;
            if (choices.Count == 0 || full) return;
            if (e.Key == Key.Enter) { if (chosen >= 0) _ = Add(choices[chosen].Place); e.Handled = true; return; }
            if (e.Key is not (Key.Down or Key.Up)) return;
            e.Handled = true;
            int next = chosen;
            while (true)
            {
                int step = Step(next, e.Key == Key.Down);
                if (step == next || step < 0 || step >= choices.Count) return;
                next = step;
                if (Addable(choices[next].Place)) break;
            }
            if (next != chosen) Choose(next);
        };

        if (found is not null) { box.Text = typed; box.CaretIndex = typed.Length; Show(found); return box; }
        CancellationTokenSource? pending = null;
        // While an input method composes (the letters of pinyin stand in the box until the characters are chosen) nothing is
        // searched; the wait of 400 ms starts once the words are in. WPF raises a composition's start and updates as
        // PreviewTextInputStart and PreviewTextInputUpdate, and its end, the characters chosen, as PreviewTextInput.
        TextCompositionManager.AddPreviewTextInputStartHandler(box, (_, _) => { composing = true; pending?.Cancel(); Searching(false); });
        TextCompositionManager.AddPreviewTextInputUpdateHandler(box, (_, _) => { composing = true; pending?.Cancel(); });
        TextCompositionManager.AddPreviewTextInputHandler(box, (_, _) =>
        {
            composing = false;
            // The characters reach the box after this event and the search reads them then; when they are the letters themselves
            // the box's text does not change again, so the search is started from here as well.
            Dispatcher.BeginInvoke(Search, System.Windows.Threading.DispatcherPriority.Input);
        });
        box.TextChanged += (_, _) => Search();
        async void Search()
        {
            pending?.Cancel(); pending?.Dispose(); pending = null;
            if (composing) return;
            pending = CancellationTokenSource.CreateLinkedTokenSource(stop);
            var token = pending.Token;
            string words = box.Text.Trim();
            if (words.Length == 0) { list.Children.Clear(); choices.Clear(); chosen = -1; rowCount = 0; Searching(false); return; }
            Searching(true);
            try
            {
                // Once typing stops for 400 ms; new words cancel what is still on its way.
                await Task.Delay(400, token);
                var answer = await PlaceFinder.Shared.SearchAsync(words, token);
                if (token.IsCancellationRequested) return;
                Show(answer);
            }
            catch (OperationCanceledException) { return; }
            catch { if (!token.IsCancellationRequested) Show(PlaceAnswer.Failed); }
            finally { if (!token.IsCancellationRequested) Searching(false); }
        }
        return box;
    }

    // What a place is, at the right of its row; abroad its country.
    private static string KindName(Place place) => place.Kind switch
    {
        PlaceKind.City => Loc.T("城市", "City"),
        PlaceKind.County => Loc.T("区县", "District"),
        PlaceKind.Street => Loc.T("街道", "Subdistrict"),
        PlaceKind.Town => Loc.T("乡镇", "Town"),
        PlaceKind.Village => Loc.T("村", "Village"),
        PlaceKind.Province => place.Name.EndsWith("自治区", StringComparison.Ordinal) ? Loc.T("自治区", "Region") : Loc.T("省", "Province"),
        _ => place.Country
    };

    // The "Enter" key: small text in a box with a thin edge, on the field's fill.
    private Border EnterKey()
    {
        var words = TextLine("Enter", 11, TextSecondary);
        var key = new Border { Child = new WeatherInkText(words) { Height = 18 }, Padding = new Thickness(6, 0, 6, 0), CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
        key.SetResourceReference(Border.BackgroundProperty, "SettingsInput");
        key.SetResourceReference(Border.BorderBrushProperty, "SettingsBorder");
        return key;
    }

    // A name with a smaller line under it, the two together centred in the row by their ink: the top of the name's glyphs to the
    // bottom of the second line's.
    private static FrameworkElement TwoLines(TextBlock name, TextBlock? under)
    {
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        if (under is null) return new WeatherInkText(name);
        under.TextTrimming = TextTrimming.CharacterEllipsis;
        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { name, under } };
        var (nameTop, _, nameHeight) = InkLine(name);
        var (_, underBottom, underHeight) = InkLine(under);
        double height = nameHeight + underHeight, ink = (nameTop + nameHeight + underBottom) / 2;
        // The stack is centred by its line boxes; moved by the difference so that its ink is centred instead.
        stack.RenderTransform = new TranslateTransform(0, height / 2 - ink);
        return stack;
    }

    // Where one line's glyphs start and end below its top, and the line's height, as the text block lays it out.
    private static (double Top, double Bottom, double Height) InkLine(TextBlock text)
    {
        var metrics = WeatherInkText.MeasureGeometry(text.Text.Length == 0 ? "0" : text.Text, text.FontFamily, text.FontSize, text.FontWeight, text.FontStyle, CultureInfo.CurrentUICulture, 1);
        return double.IsFinite(metrics.Top) ? (metrics.Top, metrics.Bottom, metrics.Height) : (0, metrics.Height, metrics.Height);
    }
}
