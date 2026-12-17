using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using BrimDeck.Core;
namespace BrimDeck;

// "天气" (WeatherSettingsPage): the place (the current location and the saved cities, with the window that adds one), the units,
// the collapsed part, the two alerts and the source. Whether the weather page shows and its size are under 展开外观.
public sealed partial class SettingsWindow
{
    internal const int WeatherSettingsPage = 24;
    private Window? _addCity;

    // The panel's first-use "选择城市" (App.OpenWeatherAddCity, once this page is shown): the add-city window over it, and the city
    // added there is the one the panel shows. A window already open over the settings is brought forward instead, and nothing is
    // left to open later.
    internal void OpenWeatherAddCity()
    {
        if (FrontDialog() || _page != WeatherSettingsPage) return;
        Dispatcher.BeginInvoke(() => ShowAddCity(true), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void WeatherSettings()
    {
        var state = WeatherData.Load(() => S);
        var lifetime = new CancellationTokenSource();
        void Save() { try { _app.QueueSave(); } catch { } }
        void Notify() { foreach (var deck in _app.Decks) deck.WeatherSelectionChanged(); }

        // ---- 位置 ----
        SectionTitle(Loc.T("位置", "Location"));
        var located = TextLine("", 11.5, TextSecondary);
        located.TextWrapping = TextWrapping.Wrap;
        // The place and how it was found. Before a location is found while BrimDeck runs, how is not known: the last place alone.
        // When this page's locating fails, it says so, not the place found before.
        bool failed = false;
        void ShowLocated()
        {
            if (failed) { located.Text = Loc.T("无法确定当前位置", "The current location could not be found"); return; }
            var city = state.LocatedCity ?? (state.TrySnapshot(state.AutoKey, out var cached) ? new City(cached.Name, 0, 0) : null);
            string how = WeatherData.LocatedByWindows ? Loc.T("由 Windows 定位确定", "Found by Windows location") : Loc.T("按网络地址估计", "Estimated from the network address");
            bool known = state.LocatedCity is not null || WeatherData.Located;
            if (city is null || City.FirstOf(city.Name) is "" or "当前位置")
            {
                located.Text = state.LocatedCity is not null ? Loc.T("当前位置", "Current location") + " · " + how : Loc.T("尚未定位", "Not located yet");
                return;
            }
            var (name, parent) = WeatherView.PlaceNames(city.Name);
            string place = Loc.T(parent.Length > 0 ? parent + " " + name : name, parent.Length > 0 ? name + ", " + parent : name);
            located.Text = known ? place + " · " + how : place;
        }
        ShowLocated();
        var useLocation = SwitchRow(Loc.T("使用当前位置", "Use current location"), located, S.Weather.UseLocation, value =>
        {
            Change(s => { s.Weather.UseLocation = value; if (!value && s.WeatherSelected < 0 && s.WeatherCities.Count > 0) s.WeatherSelected = 0; }, DeckRefresh.None);
            Notify();
        });
        var cityRows = new StackPanel();
        var add = ActionButton(Loc.T("添加城市", "Add city"), ShowAddCity);
        add.Style = (Style)FindResource("SettingsOutlineButton");
        add.HorizontalAlignment = HorizontalAlignment.Left;
        var addRow = new Border { Child = add, Padding = new Thickness(0, 10, 0, 10) };
        void FillCities()
        {
            cityRows.Children.Clear();
            var movable = new StackPanel();
            const double height = 45;
            foreach (var city in state.Cities.ToList())
            {
                var row = new Grid { Height = height, Background = Brushes.Transparent };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
                row.ColumnDefinitions.Add(new ColumnDefinition());
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var grip = new GripHandle { Width = 22, Background = Brushes.Transparent, Cursor = Cursors.SizeAll, HorizontalAlignment = HorizontalAlignment.Left, Child = Grip(TextTertiary) };
                row.Children.Add(grip);
                var levels = City.SplitLevels(city.Name);
                // The name and the levels above it, centred in the row by their ink.
                var words = new StackPanel { Orientation = Orientation.Horizontal };
                var named = new WeatherInkText(TextLine(levels.FirstOrDefault() ?? city.Name, 13, TextPrimary, FontWeights.SemiBold));
                words.Children.Add(named);
                string above = string.Join(" · ", levels.Skip(1).Take(Math.Max(0, levels.Length - 2)));
                if (above.Length > 0)
                {
                    // The levels above, smaller, on the name's baseline.
                    var parent = TextLine(above, 12, TextSecondary); parent.TextTrimming = TextTrimming.CharacterEllipsis;
                    words.Children.Add(new WeatherInkText(parent) { Margin = new Thickness(12, 0, 0, 0), BaselineWith = named });
                }
                Grid.SetColumn(words, 1); row.Children.Add(words);
                var remove = new Button { Style = (Style)FindResource("SettingsGlyphButton"), ToolTip = Loc.T("删除城市", "Remove city"), Width = 28, Height = 28, Padding = new Thickness(0), VerticalAlignment = VerticalAlignment.Center };
                var cross = Stroke("M 0,0 L 9,9 M 9,0 L 0,9", 9, 9, TextSecondary);
                cross.SetBinding(Shape.StrokeProperty, new System.Windows.Data.Binding("Foreground") { RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.FindAncestor, typeof(Button), 1) });
                remove.Content = cross;
                AutomationProperties.SetName(remove, Loc.T("删除 ", "Remove ") + city.Name);
                remove.Click += (_, _) =>
                {
                    int at = state.Cities.IndexOf(city);
                    if (at < 0) return;
                    state.Cities.RemoveAt(at);
                    if (state.Selected == at) state.Selected = S.Weather.UseLocation || state.Cities.Count == 0 ? -1 : 0;
                    else if (state.Selected > at) state.Selected--;
                    Save(); Notify(); FillCities();
                };
                Grid.SetColumn(remove, 2); row.Children.Add(remove);
                var frame = new Border { Child = row, Height = height, Tag = city, RenderTransform = new TranslateTransform(), BorderBrush = UI.Brush(_palette.RowDivider), BorderThickness = new Thickness(0, 1, 0, 0), Background = Brushes.Transparent };
                movable.Children.Add(frame);
                AttachDrag(grip, city.Name, () => movable, height, list =>
                {
                    var current = state.Selected >= 0 && state.Selected < state.Cities.Count ? state.Cities[state.Selected] : null;
                    state.Cities = list.Children.OfType<Border>().Select(item => (City)item.Tag).ToList();
                    state.Selected = current is null ? -1 : state.Cities.IndexOf(current);
                    Save(); Notify();
                });
            }
            cityRows.Children.Add(movable);
            add.IsEnabled = state.Cities.Count < DeckSettings.MaxWeatherCities;
            ToolTipService.SetShowOnDisabled(add, true);
            add.ToolTip = add.IsEnabled ? null : Loc.T($"最多保存 {DeckSettings.MaxWeatherCities} 个城市，请先删除一个。", $"At most {DeckSettings.MaxWeatherCities} cities can be saved. Remove one first.");
            addRow.BorderBrush = UI.Brush(_palette.RowDivider); addRow.BorderThickness = new Thickness(0, state.Cities.Count > 0 ? 1 : 0, 0, 0);
        }
        Action fillRows = FillCities;
        _fillWeatherCities = fillRows;
        FillCities();
        var group = new StackPanel();
        group.Children.Add(useLocation);
        group.Children.Add(cityRows);
        group.Children.Add(addRow);
        Target.Children.Add(new Border { Child = group, BorderBrush = UI.Brush(Divider), BorderThickness = new Thickness(0, 1, 0, 0), Margin = new Thickness(0, 0, 0, 28) });

        var preview = new Border { Height = 64, CornerRadius = new CornerRadius(8), Background = UI.Brush(_palette.Inset), Margin = new Thickness(0, 0, 0, 8), IsHitTestVisible = false };

        // ---- 显示 ----
        SectionTitle(Loc.T("显示", "Display"));
        string[] backdropOptions =
        [
            Loc.T("自动（按位置地貌推断）", "Auto (infer from location)"),
            Loc.T("经典双丘", "Classic hills"),
            Loc.T("高山雪峰", "Alpine peaks"),
            Loc.T("峰林丘陵", "Karst hills"),
            Loc.T("海滨港湾", "Coastal bay"),
            Loc.T("江河湖畔", "Riverside & lake"),
            Loc.T("都市天际线", "City skyline"),
            Loc.T("林海松坡", "Pine ridge"),
            Loc.T("沙丘戈壁", "Desert dunes"),
            Loc.T("平原旷野", "Open plain"),
            Loc.T("火山孤峰", "Volcanic cone"),
            Loc.T("热带椰湾", "Tropical bay"),
            Loc.T("古城檐脊", "Historic roofs"),
            Loc.T("丹霞台地", "Canyon mesa"),
            Loc.T("疏林草原", "Savanna steppe"),
            Loc.T("极地冰原", "Polar icefield"),
        ];
        Group(WeatherStyleRow(() => { Notify(); FillPreview(); }),
            Row(Loc.T("点阵天空背景", "Dot-matrix sky backdrop"),
                ProfileCombo(Loc.T("点阵天空背景", "Dot-matrix sky backdrop"), backdropOptions,
                    (int)S.Weather.DotBackdrop,
                    index => { Change(s => s.Weather.DotBackdrop = (WeatherDotBackdropMode)index); Notify(); }, 188),
                Note(Loc.T("仅点阵天空样式生效：自动结合位置海拔、周边地形与环境生成定制地平线，也可手动指定风格。", "Dot-matrix sky style: automatically adapts the horizon to local topography and environment, or pick a style manually."))),
            Row(Loc.T("温度单位", "Temperature unit"), ProfileCombo(Loc.T("温度单位", "Temperature unit"), [Loc.T("摄氏度 °C", "Celsius °C"), Loc.T("华氏度 °F", "Fahrenheit °F")],
                (int)S.Weather.Temperature, index => { Change(s => s.Weather.Temperature = (TemperatureUnit)index); FillPreview(); }, 160)),
            Row(Loc.T("风速单位", "Wind speed unit"), ProfileCombo(Loc.T("风速单位", "Wind speed unit"), [Loc.T("风力等级", "Beaufort scale"), "km/h", "m/s", "mph"],
                (int)S.Weather.Wind, index => Change(s => s.Weather.Wind = (WindUnit)index), 160)));

        // ---- 收起时 ----
        SectionTitle(Loc.T("收起时", "When collapsed"), ActionButton(Loc.T("在“收起外观”中添加天气", "Add weather in Collapsed view"), () => ShowPage(1)));
        AutomationProperties.SetName(preview, Loc.T("收起时的预览", "Preview of the island"));
        // A still preview with invented weather: what the choices below make of the collapsed part.
        void FillPreview()
        {
            var look = PanelTheme.Main;
            var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var clock = UI.Centered(DateTime.Now.ToString("HH:mm"), 12.5, look.Secondary);
            row.Children.Add(new WeatherInkText(clock) { Height = 16 });
            var badge = CompactWeatherBadge.Build(Loc.T("五常街道 · 余杭区", "San Francisco · California"), 13, 12, 2, true, S.Weather, 1, look.Primary, look.Secondary, new WeatherInks(look));
            badge.Margin = new Thickness(14, 0, 0, 0);
            row.Children.Add(badge);
            preview.Child = new Border
            {
                Background = UI.Brush(look.Hex("surface")), CornerRadius = new CornerRadius(16), Height = 32, Padding = new Thickness(14, 0, 14, 0),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Child = row
            };
        }
        FillPreview();
        Target.Children.Add(preview);
        Group(Toggle(Loc.T("位置名称", "Place name"), S.Weather.CompactCity, value => { Change(s => s.Weather.CompactCity = value); FillPreview(); }),
            Toggle(Loc.T("天气名称", "Condition"), S.Weather.CompactCondition, value => { Change(s => s.Weather.CompactCondition = value); FillPreview(); }),
            Row(Loc.T("温度", "Temperature"), ProfileCombo(Loc.T("温度", "Temperature"), [Loc.T("实际温度", "Actual"), Loc.T("体感温度", "Feels like")],
                S.Weather.CompactFeelsLike ? 1 : 0, index => { Change(s => s.Weather.CompactFeelsLike = index == 1); FillPreview(); }, 160)));

        // ---- 提醒 ----
        SectionTitle(Loc.T("提醒", "Alerts"));
        // Whether a warning or a rain alert is sent: neither shows on the collapsed row, so neither builds it again. What the
        // row does show follows the place and the readings, refreshed by Notify.
        Group(SwitchRow(Loc.T("气象预警", "Weather warnings"), Note(Loc.T("面板上显示的位置发布新的预警时提醒。", "When a new warning is issued for the place the panel shows.")),
                S.Weather.Warnings, value => { Change(s => s.Weather.Warnings = value, DeckRefresh.None); Notify(); }),
            SwitchRow(Loc.T("降雨提醒", "Rain alerts"), Note(Loc.T("两小时内将要下雨或下雪时提醒一次。", "Once when rain or snow is to start within two hours.")),
                S.Weather.RainAlerts, value => { Change(s => s.Weather.RainAlerts = value, DeckRefresh.None); Notify(); }));

        // ---- 数据来源 ----
        SectionTitle(Loc.T("数据来源", "Data source"));
        // The source is part of the place the collapsed part reads (WeatherPanel.WeatherSelection): Notify gives that part a new
        // reading and draws the row again itself, so the change does not rebuild it first.
        string[] sources = [BrimDeck.Core.WeatherSettings.AutoSource, HeFengSource.Id];
        var source = Row(Loc.T("来源", "Source"), ProfileCombo(Loc.T("来源", "Source"), [Loc.T("自动", "Automatic"), WeatherSources.Name(HeFengSource.Id)],
                Math.Max(0, Array.IndexOf(sources, S.Weather.Source)), index => { Change(s => s.Weather.Source = sources[index], DeckRefresh.None); Notify(); }, 160),
            Note(Loc.T("自动：根据地点所在的地区，自动选用合适的天气服务获取天气。\n和风天气：使用和风天气获取天气，需要填写 API Host 与 API Key。",
                "Automatic: picks a suitable weather service for the region of each place.\nQWeather: gets the weather from QWeather; needs your API Host and API Key.")));
        var dot = new Ellipse { Width = 7, Height = 7, StrokeThickness = 1.5 };
        var status = TextLine("", 11.5, TextSecondary);
        var statusText = new MarkedLine(dot, status, 6) { MinHeight = 28, Margin = new Thickness(0, 0, 16, 0) };
        void ShowStatus()
        {
            var check = HeFengMonitor.Current;
            var (text, color, filled) = !S.Weather.HeFengReady ? (Loc.T("未设置", "Not set up"), TextTertiary, false)
                : check.State switch
                {
                    HeFengState.Connected => (Loc.T("连接正常", "Connected"), _palette.Positive, true),
                    HeFengState.Failed => (Loc.T("连接失败", "Connection failed"), _palette.Negative, true),
                    _ => (Loc.T("已设置", "Set up"), TextSecondary, true)
                };
            status.Text = text; status.Foreground = UI.Brush(TextSecondary);
            dot.Stroke = UI.Brush(color); dot.Fill = filled ? UI.Brush(color) : Brushes.Transparent;
            status.ToolTip = check.State is HeFengState.Failed or HeFengState.NotSent ? check.Detail : null;
        }
        void OnStatus(HeFengCheck _) { if (!Dispatcher.CheckAccess()) Dispatcher.BeginInvoke(ShowStatus); else ShowStatus(); }
        ShowStatus();
        var fill = ActionButton(Loc.T("设置", "Set up"), () => { ShowHeFengDialog(); ShowStatus(); });
        fill.Style = (Style)FindResource("SettingsOutlineButton");
        var hefengControls = new StackPanel { Orientation = Orientation.Horizontal };
        hefengControls.Children.Add(statusText); hefengControls.Children.Add(fill);
        var hefeng = Row(WeatherSources.Name(HeFengSource.Id), hefengControls,
            Note(Loc.T("可选。填写自己的 API Host 与 API Key 后，可在“来源”中选择和风天气。", "Optional. Once your own API host and key are filled in, QWeather can be chosen as the source.")));
        Group(source, hefeng);

        // The place found as the page opens: the row under "使用当前位置" says where and how.
        async Task LocateAsync()
        {
            try
            {
                var city = await WeatherData.LocateAsync(S.Weather, lifetime.Token);
                if (lifetime.IsCancellationRequested) return;
                if (city is null) { failed = true; ShowLocated(); return; }
                state.LocatedCity = city;
                WeatherLive.Located(city);
                ShowLocated();
            }
            catch (Exception) when (!lifetime.IsCancellationRequested) { failed = true; ShowLocated(); }
            catch { }
        }
        if (S.Weather.UseLocation) _ = LocateAsync();
        HeFengMonitor.Changed += OnStatus;
        // The page rebuilt (opened again from the panel, or after a change) sets its own rows first and this one leaves after: only its
        // own rows are let go, or the new page's would no longer be filled when a city is added.
        cityRows.Unloaded += (_, _) => { HeFengMonitor.Changed -= OnStatus; lifetime.Cancel(); lifetime.Dispose(); if (ReferenceEquals(_fillWeatherCities, fillRows)) _fillWeatherCities = null; };
    }

    // The saved cities' rows of the page on screen, filled again after a city is added.
    private Action? _fillWeatherCities;

    private TextBlock Note(string text)
    {
        var note = TextLine(text, 11.5, TextSecondary);
        note.TextWrapping = TextWrapping.Wrap;
        return note;
    }

    // A switch with its title and a line under it, as the rows with a description are.
    private Grid SwitchRow(string title, TextBlock note, bool value, Action<bool> changed)
    {
        var toggle = new CheckBox { Style = (Style)FindResource("SettingsToggle"), IsChecked = value, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(toggle, title);
        toggle.Checked += (_, _) => changed(true); toggle.Unchecked += (_, _) => changed(false);
        return Row(title, toggle, note);
    }

    // ---- QWeather ----

    // The window for QWeather's API host and key, with the test of the connection.
    private void ShowHeFengDialog()
    {
        var shell = SyncDialog(WeatherSources.Name(HeFengSource.Id), 460);
        // The steps in the console, by the names QWeather's own documents give its pages.
        string[] steps = Loc.IsEnglish
            ? ["Sign in to the QWeather console (console.qweather.com). Under Project Management, open a project (create one if there is none), choose Create credential in its credentials, pick API KEY as the authentication method and create it. Copy the API key it shows.",
               "On the console's Settings page, copy your API host. It looks like h2a9cf3mhs.xy.qweatherapi.com.",
               "Paste both below. They are saved when this window closes; the key is stored encrypted on this PC."]
            : ["登录和风天气控制台（console.qweather.com），在“项目管理”中打开一个项目（没有时先创建），在凭据设置区域点“创建凭据”，身份认证方式选“API KEY”后创建，复制显示的 API KEY。",
               "在控制台的“设置”页复制 API Host，形如 h2a9cf3mhs.xy.qweatherapi.com。",
               "把两项粘贴到下面。关闭窗口时保存，密钥加密保存在本机。"];
        var list = new StackPanel { Margin = new Thickness(0, 0, 0, 16) };
        for (int i = 0; i < steps.Length; i++)
        {
            var step = new Grid { Margin = new Thickness(0, i > 0 ? 6 : 0, 0, 0) };
            step.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
            step.ColumnDefinitions.Add(new ColumnDefinition());
            step.Children.Add(TextLine((i + 1) + ".", 12, TextSecondary));
            var words = TextLine(steps[i], 12, TextSecondary); words.TextWrapping = TextWrapping.Wrap;
            Grid.SetColumn(words, 1); step.Children.Add(words);
            list.Children.Add(step);
        }
        shell.Body.Children.Add(list);
        FrameworkElement Field(string label, Control input)
        {
            var cell = new StackPanel { Margin = new Thickness(0, 0, 0, 14) };
            var caption = TextLine(label, 12, TextSecondary); caption.Margin = new Thickness(0, 0, 0, 6);
            cell.Children.Add(caption); cell.Children.Add(input);
            return cell;
        }
        var host = new TextBox { Style = (Style)FindResource("SettingsField"), Text = S.Weather.HeFengHost };
        shell.Body.Children.Add(Field("API Host", host));
        var key = new PasswordBox { Style = (Style)FindResource("SettingsPassword"), MaxLength = 4096 };
        string saved = "";
        try { saved = WeatherSecrets.Key; key.Password = saved; }
        catch
        {
            key.IsEnabled = false;
            shell.Body.Children.Add(TextLine(Loc.T("无法读取已保存的密钥。请检查密钥文件后重新打开设置。", "The saved key cannot be read. Check the key file, then open the settings again."), 11, TextSecondary));
        }
        // Saved once, when the window closes or before a test, and only what changed; the panels read again then.
        bool Save()
        {
            bool changed = false;
            if (host.Text.Trim() != S.Weather.HeFengHost) { S.Weather.HeFengHost = host.Text.Trim(); changed = true; }
            if (key.IsEnabled && key.Password != saved)
            {
                try { WeatherSecrets.Write(key.Password); saved = key.Password; changed = true; }
                catch { MessageBox.Show(shell.Window, Loc.T("密钥保存失败。请检查写入权限后重试。", "The key could not be saved. Check the write permissions and try again.")); }
            }
            if (!changed) return false;
            _app.QueueSave(); HeFengMonitor.Invalidate();
            foreach (var deck in _app.Decks) deck.WeatherSelectionChanged();
            return true;
        }
        shell.Window.Closed += (_, _) => Save();
        shell.Body.Children.Add(Field("API Key", key));
        var result = TextLine("", 11.5, TextSecondary); result.TextWrapping = TextWrapping.Wrap; result.VerticalAlignment = VerticalAlignment.Center; result.Margin = new Thickness(12, 0, 0, 0);
        var test = ActionButton(Loc.T("测试连接", "Test connection"), () => { });
        test.Style = (Style)FindResource("SettingsOutlineButton");
        test.Click += async (_, _) =>
        {
            Save();
            test.IsEnabled = false; result.Text = Loc.T("正在测试…", "Testing…"); result.Foreground = UI.Brush(TextSecondary);
            HeFengCheck check;
            try { check = await HeFengSource.ProbeAsync(S.Weather, _app.Lifetime.Token); }
            catch { check = new(HeFengState.Failed, Loc.T("无法完成测试", "The test could not complete"), default); }
            test.IsEnabled = true;
            (result.Text, result.Foreground) = check.State == HeFengState.Connected
                ? (Loc.T("连接正常", "Connected"), UI.Brush(_palette.Positive))
                : (check.Detail, UI.Brush(check.State == HeFengState.Failed ? _palette.Negative : TextSecondary));
        };
        var testRow = new DockPanel { Margin = new Thickness(0, 4, 0, 0) };
        DockPanel.SetDock(test, Dock.Left); testRow.Children.Add(test); testRow.Children.Add(result);
        shell.Body.Children.Add(testRow);
        shell.Window.ShowModal();
    }

    // The weather page's look: the classic two columns with charts, or the dot-matrix sky (whose dot icon the collapsed part takes).
    private FrameworkElement WeatherStyleRow(Action notify)
    {
        var title = Loc.T("外观样式", "View style");
        var options = new UniformGrid { Columns = 2, Width = 216 };
        foreach (var (style, label) in new[] { (WeatherViewStyle.Standard, Loc.T("经典", "Classic")), (WeatherViewStyle.DotMatrix, Loc.T("点阵天空", "Dot matrix")) })
        {
            var option = new RadioButton { Content = label, Style = (Style)FindResource("SettingsSegment"), GroupName = "WeatherStyle", IsChecked = S.Weather.Style == style };
            AutomationProperties.SetName(option, title + " · " + label);
            option.Checked += (_, _) => { Change(s => s.Weather.Style = style); notify(); };
            options.Children.Add(option);
        }
        return Row(title, SegmentBorder(options));
    }

    private void WeatherSizeControls()
    {
        bool dot = S.Weather.Style == WeatherViewStyle.DotMatrix;
        var dimensions = new Grid { Margin = new Thickness(0, 8, 0, 0) }; dimensions.ColumnDefinitions.Add(new()); dimensions.ColumnDefinitions.Add(new());
        var width = Dimension(Loc.T("宽度", "Width"), dot ? S.WeatherDotWidth : S.WeatherWidth, 440, 1200,
            value => Resize(s => { if (s.Weather.Style == WeatherViewStyle.DotMatrix) s.WeatherDotWidth = value; else s.WeatherWidth = value; }, DeckPage.Weather));
        width.Margin = new Thickness(0, 0, 20, 0); dimensions.Children.Add(width);
        var height = Dimension(Loc.T("高度", "Height"), dot ? S.WeatherDotHeight : S.WeatherHeight, 140, 400,
            value => Resize(s => { if (s.Weather.Style == WeatherViewStyle.DotMatrix) s.WeatherDotHeight = value; else s.WeatherHeight = value; }, DeckPage.Weather));
        height.Margin = new Thickness(20, 0, 0, 0); Grid.SetColumn(height, 1); dimensions.Children.Add(height);
        Target.Children.Add(dimensions);
    }
}
