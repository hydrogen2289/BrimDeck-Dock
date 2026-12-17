using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Shapes;
using BrimDeck.Core;

namespace BrimDeck;

public partial class MainWindow
{
    private readonly HashSet<ProviderId> _modelApps = [];
    private readonly HashSet<ProviderId> _knownModelApps = [];
    private UsageDateRange? _customRange;
    private DateTime? _historyStart;
    private ScrollViewer? _modelScroll;
    private double _modelScrollOffset;
    private Window? _detailPopup;
    // Set while a pop-up is closed without its fade (ShowModelDetails).
    private bool _popupAtOnce;
    // Model-details usage trend: Cost when true, Tokens when false (session only).
    private bool _trendCost;
    // Model-details usage trend: a bar per hour when true, per day when false. Choosing a period sets it again: by hour for a single
    // day (today, or a range of one day), by day for more.
    private bool _trendHourly;
    // The model details show the usage trend chart in place of the table (the toolbar's chart button; session only).
    private bool _modelChart;
    internal UsageDateRange ModelRange => _customRange ?? UsageDateRange.Recent(_days, DateTime.Today);

    private Button DetailLink(UIElement content, string name, Action click)
    {
        var button = new Button { Content = content, Style = (Style)FindResource("DetailLinkButton") };
        AutomationProperties.SetName(button, name);
        button.Click += (_, _) => click();
        return button;
    }

    private void SynchronizeModelSelection(IReadOnlyList<ProviderId> apps)
    {
        bool all = _knownModelApps.SetEquals(_modelApps);
        var enabled = apps.ToHashSet();
        _modelApps.IntersectWith(enabled);
        if (all || _modelApps.Count == 0) _modelApps.UnionWith(enabled);
        _knownModelApps.Clear(); _knownModelApps.UnionWith(enabled);
    }

    internal void OpenModelDetails(ProviderId provider, int days)
    {
        if (!IsUsagePage && Settings.UsagePage) SelectPage(DeckPage.Usage, remember: false);
        _modelApps.Clear(); _modelApps.Add(provider);
        _knownModelApps.Clear(); _knownModelApps.UnionWith(Settings.StatisticsProviders);
        _usageHandover = _details ? Handover.Dissolve : Handover.Forward;
        _customRange = null; _historyStart = null; _days = days; _details = true; _trendHourly = days == 1;
        ResetModelScroll(); RenderUsage();
    }

    private void ResetModelScroll() { _modelScroll?.ScrollToTop(); _modelScroll = null; _modelScrollOffset = 0; }
    internal void ToggleModelApp(ProviderId provider)
    {
        if (!_modelApps.Contains(provider)) _modelApps.Add(provider);
        else if (_modelApps.Count > 1) _modelApps.Remove(provider);
        _usageHandover = Handover.Dissolve; ResetModelScroll(); RenderUsage();
    }
    internal void SelectModelPeriod(int days)
    {
        _ = UsageDateRange.Recent(days, DateTime.Today);
        _days = days; _customRange = null; _historyStart = null; _trendHourly = days == 1; _usageHandover = Handover.Dissolve; ResetModelScroll(); RenderUsage();
    }
    internal void SelectModelRange(UsageDateRange range)
    {
        if (range.End > DateTime.Today) throw new ArgumentException(Loc.T("结束日期不能晚于今天。", "The end date cannot be later than today."));
        _customRange = range; _trendHourly = range.Start == range.End; _usageHandover = Handover.Dissolve; ResetModelScroll();
        // The logs are read back only as far as the range shown needs: a later range lets the next refresh drop what is before it.
        var earliest = _historyStart ?? DateTime.Today.AddDays(-29);
        _historyStart = range.Start < DateTime.Today.AddDays(-29) ? range.Start : null;
        if (range.Start < earliest) _ = RefreshAsync();
        RenderUsage();
    }

    private string ModelPeriodLabel => _customRange is { } range ? $"{range.Start:MM-dd}–{range.End:MM-dd}" : PeriodName(_days);
    private static string PeriodName(int days) => days == 1 ? Loc.T("今日", "Today") : Loc.T($"{days} 天", $"{days} days");

    private System.Windows.Controls.ToolTip? _backToolTip;
    // content wraps the label when the button shows more than its text; toolTip false leaves only the accessible name.
    private Button ModelAction(string text, string name, Action click, bool active = false, bool icon = false,
        string style = "ToolbarActionButton", double height = 24, bool toolTip = true, Func<TextBlock, UIElement>? content = null)
    {
        var label = UI.Centered(text, icon ? 14 : 12, Look.Secondary, font: icon ? Fonts.IconMdl2 : null);
        label.ClearValue(TextBlock.ForegroundProperty); label.ClearValue(TextBlock.FontWeightProperty);
        var button = new Button { Content = content is null ? label : content(label), Height = height, Padding = new Thickness(icon ? 6 : 9, 0, icon ? 6 : 9, 0),
            Style = (Style)FindResource(style), Tag = active ? "Selected" : null, ToolTip = toolTip ? name : null };
        // The toolbar look's 6 DIP corner comes from its style's own resources, which a theme does not replace: square in a pixel theme.
        if (style == "ToolbarActionButton") button.Resources["SegmentCorner"] = new CornerRadius(Look.Corner(6));
        AutomationProperties.SetName(button, name); button.Click += (_, _) => click(); return button;
    }

    private string StatisticsTheme(ProviderId id) => Settings.EnabledApps.FirstOrDefault(app => app.UsageSource == id) is { } app ? Look.AppTheme(app) : Look.DefaultAppColor(id);

    private FrameworkElement ModelApplicationFilter(IReadOnlyList<ProviderId> apps, int stage)
    {
        if (stage == 4)
            return ModelAction(Loc.T($"应用 · {_modelApps.Count} ▾", $"Apps · {_modelApps.Count} ▾"), Loc.T("筛选应用", "Filter apps"), () => OpenModelApplications(apps), toolTip: false);
        var strip = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var app in apps)
        {
            var name = AppPresets.Name(app);
            var label = stage == 0 ? name : stage == 1 ? name.Length > 3 ? name[..3] + "…" : name : name[..1];
            UIElement Tab(TextBlock shown)
            {
                // A hidden SemiBold copy reserves the selected width, so selecting a tab does not resize it.
                var reserve = UI.Centered(label, 12, Look.Secondary, FontWeights.SemiBold); reserve.Visibility = Visibility.Hidden;
                var text = new Grid { Children = { reserve, shown } };
                if (stage < 2) return text;
                var dot = new Ellipse { Width = 6, Height = 6, Fill = UI.Brush(StatisticsTheme(app)), Margin = new Thickness(0, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center };
                return new StackPanel { Orientation = Orientation.Horizontal, Children = { dot, text } };
            }
            var button = ModelAction(label, Loc.T("筛选 ", "Filter ") + name, () => ToggleModelApp(app), _modelApps.Contains(app),
                style: "SegmentButton", height: 22, toolTip: false, content: Tab);
            button.Padding = new Thickness(stage >= 2 ? 5 : 8, 0, stage >= 2 ? 5 : 8, 0);
            strip.Children.Add(button);
        }
        return new Border { Child = strip, Background = UI.Brush(Look.Fill), CornerRadius = new CornerRadius(Look.Corner(6)), Padding = new Thickness(1) };
    }

    private Button ModelDateButton(bool iconOnly)
    {
        Button button = null!;
        button = ModelAction(iconOnly ? "\uE787" : ModelPeriodLabel, Loc.T("按时间", "By date"), () => OpenModelDates(button), _customRange is not null, iconOnly, toolTip: false);
        if (!iconOnly)
        {
            var content = new StackPanel { Orientation = Orientation.Horizontal };
            var icon = UI.Centered("\uE787", 12, Look.Secondary, font: Fonts.IconMdl2);
            // The calendar glyph sits slightly above the label; move the glyph, not the label. The top margin centers it
            // 2/3 DIP lower (one device pixel at 150%), and layout rounding keeps it on whole pixels at every scale.
            icon.Margin = new Thickness(0, 4.0 / 3, 0, 0); content.Children.Add(icon);
            var label = UI.Centered(_customRange is null ? Loc.T("按时间", "By date") : ModelPeriodLabel, 12, _customRange is null ? Look.Secondary : Look.Primary);
            label.Margin = new Thickness(6, 0, 0, 0); content.Children.Add(label); button.Content = content;
        }
        return button;
    }

    // The toolbar's width for its filters, and the table's size tiers.
    private double ModelToolbarRoom => Math.Max(0, ContentCanvas.Width - ModelToolbar.Margin.Left - ModelToolbar.Margin.Right - 36);
    private (bool Expanded, bool Compact, bool Tiny) ModelTiers =>
        (ContentCanvas.Width >= 600, ContentCanvas.Width < 640 || ContentCanvas.Height < 170, ContentCanvas.Height < 170);
    // What the model details were last built for: the table's tiers, the header's height (UnfittedHeader steps with the panel's
    // height), and the room within which the toolbar's stage holds.
    private ((bool Expanded, bool Compact, bool Tiny) Tiers, double Header)? _modelTiersBuilt;
    private (double Need, double Wider) _modelToolbarFits;

    // Whether the model details as built still fit the panel's size. Between the tiers the table's model column and the toolbar
    // stretch by themselves, so a resize builds them again only where one changes: building every row on each frame of the drag
    // made it stutter once the list grew long.
    private bool ModelDetailsFit()
    {
        double room = ModelToolbarRoom;
        return _modelTiersBuilt == (ModelTiers, PanelHeader.ToolbarFor(ContentCanvas.Height)) && room >= _modelToolbarFits.Need && room < _modelToolbarFits.Wider;
    }

    private void RenderModelToolbar(IReadOnlyList<ProviderId> apps)
    {
        ModelToolbar.ColumnDefinitions.Clear();
        ModelToolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
        ModelToolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        ModelToolbar.ColumnDefinitions.Add(new ColumnDefinition());
        // The chart button beside the sync button names what a click shows next, and is bright while the chart shows.
        string chartName = _modelChart ? Loc.T("显示明细", "Show details") : Loc.T("显示图表", "Show chart");
        ModelChartButton.ToolTip = chartName; AutomationProperties.SetName(ModelChartButton, chartName);
        if (_modelChart) ModelChartButton.SetResourceReference(ForegroundProperty, "PanelPrimary"); else ModelChartButton.ClearValue(ForegroundProperty);
        var back = ModelAction("\uE76B", Loc.T("返回用量", "Back to usage"), () => ShowModelDetails(false), icon: true);
        _backToolTip ??= UI.LeftwardToolTip(null!);
        _backToolTip.Content = back.ToolTip; back.ToolTip = _backToolTip;
        ModelToolbar.Children.Add(back);
        var filters = new Grid { Name = "ModelFilters", HorizontalAlignment = HorizontalAlignment.Left };
        for (int i = 0; i < 5; i++) filters.ColumnDefinitions.Add(new ColumnDefinition
        { Width = i % 2 == 0 ? GridLength.Auto : new GridLength(8) });
        Border Periods(double padding) => Segmented(new[] { 1, 7, 30 }.Select(days => new SegmentItem(PeriodName(days), PeriodName(days),
            _customRange is null && days == _days, () => SelectModelPeriod(days))).ToList(), 12, 22, padding, centerText: true, glide: "periods");
        var periods = Periods(7);
        FrameworkElement applications = null!; Button dates = null!;
        double available = ModelToolbarRoom;
        // The room this stage needs and the room the stage before it needed: the toolbar holds while the room stays between them.
        double need = 0, wider = double.PositiveInfinity;
        for (int stage = 0; stage <= 4; stage++)
        {
            applications = ModelApplicationFilter(apps, stage);
            // From stage 3 the date button shows only the calendar icon, with or without a custom range; a selected range keeps its highlight.
            dates = ModelDateButton(stage >= 3);
            if (stage == 4) periods = Periods(3);
            foreach (var element in new[] { applications, periods, dates }) element.Measure(new Size(double.PositiveInfinity, 28));
            double width = applications.DesiredSize.Width + periods.DesiredSize.Width + dates.DesiredSize.Width + 16;
            if (width <= available) { need = width; break; }
            wider = width;
            if (stage == 4)
                applications = ModelAction(Loc.T("应用 ▾", "Apps ▾"), Loc.T("筛选应用", "Filter apps"), () => OpenModelApplications(apps), toolTip: false);
        }
        _modelToolbarFits = (need, wider);
        Grid.SetColumn(periods, 2); Grid.SetColumn(dates, 4);
        filters.Children.Add(applications); filters.Children.Add(periods); filters.Children.Add(dates);
        Grid.SetColumn(filters, 2); ModelToolbar.Children.Add(filters);
    }

    private void ModelChart_Click(object sender, RoutedEventArgs e)
    {
        _modelChart = !_modelChart; _usageHandover = Handover.Dissolve; RenderUsage();
    }

    private void OpenModelDates(FrameworkElement anchor)
    {
        var range = ModelRange;
        var popup = new ModelDateWindow(range, Look);
        void PreserveReturnArea() => _popupReturnArea = new Rect(popup.PointToScreen(new Point()), popup.PointToScreen(new Point(popup.ActualWidth, popup.ActualHeight)));
        popup.Applied += selected =>
        {
            PreserveReturnArea();
            SelectModelRange(selected);
        };
        popup.Cancelled += PreserveReturnArea;
        ShowModelPopup(popup, anchor);
    }

    private void OpenModelApplications(IReadOnlyList<ProviderId> apps)
    {
        var stack = new StackPanel();
        var popup = new Window { Title = Loc.T("筛选应用", "Filter apps"), Width = 210, SizeToContent = SizeToContent.Height, WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize, AllowsTransparency = true, Background = Brushes.Transparent, ShowInTaskbar = false, Topmost = true }; Look.Text(popup);
        foreach (var app in apps)
        {
            Button button = null!;
            button = ModelAction(AppPresets.Name(app), Loc.T("筛选 ", "Filter ") + AppPresets.Name(app), () =>
            { ToggleModelApp(app); button.Tag = _modelApps.Contains(app) ? "Selected" : null; }, _modelApps.Contains(app), toolTip: false);
            button.Margin = new Thickness(0, 3, 0, 3); stack.Children.Add(button);
        }
        popup.Content = new Border { Child = stack, Background = UI.Brush(Look.Glass("popup")), CornerRadius = new CornerRadius(Look.Corner(10)), Padding = new Thickness(8), BorderBrush = UI.Brush(Look.Hex("popupBorder")), BorderThickness = new Thickness(1) };
        ShowModelPopup(popup, ModelToolbar);
    }

    private void ShowModelPopup(Window popup, FrameworkElement anchor)
    {
        if (_detailPopup is not null) { _detailPopup.Activate(); return; }
        _leave.Stop(); _popupReturnArea = null; _detailPopup = popup; popup.Owner = this;
        // Drawn at the panel's scale, as the panel it opens from.
        if (popup.Content is FrameworkElement scaled) UI.Scale(scaled, _scale);
        if (double.IsFinite(popup.Width)) popup.Width *= _scale;
        // A layered window renders grayscale text unless told otherwise; ClearType is safe over its rounded background only while
        // that is opaque (it is as see-through as the panel's surface).
        Look.GlassText(popup);
        var point = anchor.PointToScreen(new Point(anchor.ActualWidth, anchor.ActualHeight));
        var transform = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
        point = transform.Transform(point);
        // The work area of the panel's monitor in this window's DIPs, the same units as the point above. SystemParameters.WorkArea
        // is the primary monitor's, at the scale the session started with.
        var (_, panelWork, _) = Native.WindowsHost.MonitorScreen(MonitorHandle) ?? Native.WindowsHost.PrimaryScreen();
        var work = new Rect(transform.Transform(panelWork.TopLeft), transform.Transform(panelWork.BottomRight));
        popup.Left = Math.Clamp(point.X - popup.Width, work.Left, Math.Max(work.Left, work.Right - popup.Width)); popup.Top = point.Y + 3;
        popup.PreviewKeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Escape) { popup.Close(); SetExpanded(false, keyboard: true); e.Handled = true; } };
        // Closing an active owned window also raises Deactivated. Do not close it
        // again from that nested native activation message.
        // A closing pop-up leaves as the monitor page's card does (Soft.Leave), and the panel takes it as closed from the start of
        // that: the result it was closed for shows at once, and another pop-up may open meanwhile.
        bool closing = false, left = false;
        popup.Closing += (_, e) =>
        {
            closing = true; if (ReferenceEquals(_detailPopup, popup)) _detailPopup = null;
            if (left || _popupAtOnce || _app.Exiting || popup.Content is not UIElement content || !Animates) return;
            e.Cancel = true; left = true; popup.IsHitTestVisible = false;
            Soft.Leave(content, () => popup.Close());
            // The leave is the only thing that closes it now, and an animation replaced on the same property never completes,
            // so the pop-up closes on its own a little after the leave should have ended.
            var fallback = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(Soft.Quick + 250) };
            fallback.Tick += (_, _) => { fallback.Stop(); if (popup.IsLoaded) popup.Close(); };
            fallback.Start();
            RenderUsage();
        };
        popup.Deactivated += (_, _) => { if (!closing && popup.IsVisible) popup.Close(); };
        popup.Closed += (_, _) =>
        {
            if (ReferenceEquals(_detailPopup, popup)) _detailPopup = null;
            // A pop-up that faded out had the page brought up to date when it began to leave.
            if (!left) RenderUsage();
            if (_expanded && !IsMouseOver) PointerChanged(false);
        };
        // The pop-up enters once its first frame has been drawn: a layered window takes a frame or two to come up, and an
        // entrance started before Show lost its beginning to them and popped in. Until then its content is held out of sight.
        if (Animates && popup.Content is UIElement entering)
        {
            entering.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0, 0, TimeSpan.Zero));
            // Once only, and not when it was closed before its first frame: the entrance would replace the leave's fade, whose
            // end is what closes it.
            EventHandler? enter = null;
            enter = (_, _) => { popup.ContentRendered -= enter; if (!left && popup.IsVisible) Soft.Enter(entering); };
            popup.ContentRendered += enter;
        }
        popup.Show(); popup.Activate();
    }

    private readonly record struct TokenTotals(long Input, long CacheWrite, long CacheRead, long Output, long Total);

    private static TokenTotals SumTokens(IReadOnlyList<TokenEntry> entries)
    {
        long input = 0, write = 0, read = 0, output = 0, total = 0;
        for (int i = 0; i < entries.Count; i++)
        {
            var t = entries[i];
            input += t.Input;
            write += t.CacheWrite + t.CacheWriteHour;
            read += t.CacheRead;
            output += t.Output;
            total += t.Total;
        }
        return new(input, write, read, output, total);
    }

    private static string TokenBreakdown(TokenTotals totals) =>
        Loc.T($"输入 {totals.Input:N0}\n缓存写入 {totals.CacheWrite:N0}\n缓存读取 {totals.CacheRead:N0}\n输出 {totals.Output:N0}\nToken 合计 {totals.Total:N0}",
            $"Input {totals.Input:N0}\nCache write {totals.CacheWrite:N0}\nCache read {totals.CacheRead:N0}\nOutput {totals.Output:N0}\nTotal tokens {totals.Total:N0}");

    internal static void ClearModelDetailsStaticCaches()
    {
        TextWidths.Clear();
        ClearUsagePanelCaches();
    }

    // Every record in a row shares one model name and application, so the first record finds the row's prices.
    // A price table: one column per prompt-size tier, so standard and long-context prices sit side by side; DeepSeek's own prices
    // show their peak and off-peak columns the same way.
    // source is the snapshot the row's records came from.
    private FrameworkElement PriceBreakdown(ModelUsageRow record, ProviderSnapshot? source)
    {
        var grid = new Grid();
        void Cell(string text, int row, int column, string? color = null, bool right = false, int span = 1, Thickness margin = default)
        {
            var block = new BrowserLabel { Text = text, TextAlignment = right ? TextAlignment.Right : TextAlignment.Left, Margin = margin };
            if (color is not null) block.Foreground = UI.Brush(color);
            Typography.SetNumeralAlignment(block, FontNumeralAlignment.Tabular);
            while (grid.RowDefinitions.Count <= row) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(block, row); Grid.SetColumn(block, column); Grid.SetColumnSpan(block, span); grid.Children.Add(block);
        }
        // When every cost comes from the API, only the prices recovered from those amounts are the ones actually charged;
        // catalog prices would describe a cost that was never calculated.
        // A merged Cursor plan's included records share its weekly amount; their prices are the ones worked out from it.
        // Prices the application lists for the model itself (Command Code) are the ones its amounts were worked out from.
        var listed = source?.ListedPrices is { } prices && prices.TryGetValue(record.Entries[0].Model, out var own) ? own : null;
        bool shared = listed is null && source?.WeeklyShares == true && record.Entries.All(t => t.FittedCost || t.ReportedCostUsd is null);
        var recovery = listed is null && !shared && record.Entries.All(t => t.ReportedCostUsd is not null) ? Pricing.FromReported(record.Entries) : null;
        var derived = shared ? source!.WeeklyPrices : recovery?.Prices;
        var model = listed ?? (recovery is null && !shared ? _app.Prices.Match(record.Entries[0]) : null);
        var tiers = model?.Tiers.Where(t => t.MinimumPromptTokens > 0).ToArray() ?? [];
        var columns = derived is not null ? [derived] : model is null ? [] : tiers.Select(t => t.Prices).Prepend(model.Tiers.LastOrDefault(t => t.MinimumPromptTokens <= 0)?.Prices ?? model.Prices)
            .Select(prices => _app.Prices.Effective(model, prices)).ToArray();
        bool peak = derived is null && tiers.Length == 0 && model?.OffPeakPrices is not null;
        if (peak) columns = [.. columns, _app.Prices.Effective(model!, model!.OffPeakPrices!)];
        for (int i = 0; i <= columns.Length; i++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        int span = columns.Length + 1, line = 0;
        Cell($"{AppPresets.Name(record.Provider)} · {record.Model}", line++, 0, span: span, margin: new Thickness(0, 0, 0, 3));
        string[] headings = tiers.Length > 0 ? [.. Enumerable.Range(0, columns.Length).Select(i => i == 0 ? $"< {UI.Number(tiers[0].MinimumPromptTokens)}"
                : i < tiers.Length ? $"{UI.Number(tiers[i - 1].MinimumPromptTokens)}–{UI.Number(tiers[i].MinimumPromptTokens)}" : $"≥ {UI.Number(tiers[i - 1].MinimumPromptTokens)}")]
            : peak ? [Loc.T("高峰", "Peak"), Loc.T("低峰", "Off-peak")] : [];
        for (int i = 0; i < headings.Length; i++) Cell(headings[i], line, i + 1, Look.Secondary, true, margin: new Thickness(16, 0, 0, 0));
        if (headings.Length > 0) line++;
        // DeepSeek charges no cache write: a token written to the cache costs the input price, so the row would only repeat it.
        (string Label, Func<TokenPrices, decimal?> Price)[] kinds =
        [
            (Loc.T("输入", "Input"), p => p.Input), (Loc.T("输出", "Output"), p => p.Output), (Loc.T("缓存写入", "Cache write"), p => peak ? null : p.CacheWrite),
            (Loc.T("缓存写入（1 小时）", "Cache write (1 hour)"), p => p.CacheWriteHour == p.CacheWrite ? null : p.CacheWriteHour), (Loc.T("缓存读取", "Cache read"), p => p.CacheRead),
        ];
        foreach (var (label, price) in kinds.Where(kind => columns.Any(prices => kind.Price(prices) is not null)))
        {
            Cell(label, line, 0, Look.Secondary);
            for (int i = 0; i < columns.Length; i++)
                Cell(price(columns[i]) is { } value ? "$" + (value * 1_000_000m).ToString("0.00####", System.Globalization.CultureInfo.InvariantCulture) : "—",
                    line, i + 1, right: true, margin: new Thickness(16, 0, 0, 0));
            line++;
        }
        string note = shared ? derived is null ? Loc.T("单价尚未推算出来", "The prices have not been worked out yet")
            : Loc.T("USD / 百万 Token · 根据每周已用金额推算", "USD per million tokens · worked out from the weekly amount used") : recovery switch
        {
            { Status: RecoveryStatus.Recovered } => Loc.T("USD / 百万 Token · 根据接口金额推算", "USD per million tokens · worked out from the API amounts"),
            { Status: RecoveryStatus.TooFewRecords, Records: var count } => Loc.T($"所选时段只有 {count} 条记录，不足以推算单价",
                $"The selected period has only {Loc.Count(count, "record", "records")}, too few to work out the prices"),
            { Status: RecoveryStatus.Undetermined } => Loc.T("所选时段的记录不足以确定各项单价", "The records in the selected period cannot determine each price"),
            { Status: RecoveryStatus.Inconsistent } => Loc.T("各条记录的金额不符合固定单价，无法推算单价", "The amounts of the records do not fit fixed prices, so the prices cannot be worked out"),
            _ => model is null ? Loc.T("未找到该模型的单价", "No unit price was found for this model")
                : Loc.T("USD / 百万 Token", "USD per million tokens") + (listed is null ? "" : Loc.T($" · {AppPresets.Name(record.Provider)} 标价", $" · {AppPresets.Name(record.Provider)} list prices"))
                    + (tiers.Length > 0 ? Loc.T(" · 按单次请求的输入量分档", " · tiered by the input of each request") : peak ? Loc.T(" · DeepSeek 官方价", " · DeepSeek list prices") : ""),
        };
        Cell(note, line++, 0, Look.Secondary, span: span, margin: new Thickness(0, columns.Length == 0 ? 0 : 3, 0, 0));
        if (peak) Cell(Pricing.PeakHours, line, 0, Look.Secondary, span: span);
        return grid;
    }

    // A line's width in whole DIPs as a Centered text block (tabular figures) measures it, kept across rebuilds: the details are
    // built again every minute and when a resize ends, mostly with the same figures. Named apart from the shelf's TextWidth: with
    // the same name it was the closer match for the shelf's three-argument calls, which then measured "123" 3 DIP too wide and
    // gave whole category names a tip.
    private static readonly Dictionary<(string Text, string Font, double Size, int Weight), double> TextWidths = [];
    private static double ModelTextWidth(string text, double size, FontWeight weight)
    {
        var key = (text, UI.PanelFont.Source, size, weight.ToOpenTypeWeight());
        if (TextWidths.TryGetValue(key, out var width)) return width;
        if (TextWidths.Count >= 4096) TextWidths.Clear();
        var block = UI.Centered(text, size, "#FFFFFF", weight);
        block.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return TextWidths[key] = Math.Ceiling(block.DesiredSize.Width);
    }

    private void RenderModels(IReadOnlyList<ProviderSnapshot> snapshots)
    {
        var result = ModelUsage.Filter(snapshots, _modelApps, ModelRange);
        var (expanded, compact, tiny) = ModelTiers;
        _modelTiersBuilt = ((expanded, compact, tiny), PanelHeader.ToolbarFor(ContentCanvas.Height));
        double font = tiny ? 11.5 : 12.5, rowHeight = tiny ? 22 : 27, headerHeight = tiny ? 18 : 22, totalHeight = tiny ? 24 : 29;
        // Give the hover background room on both sides without shifting the columns or narrowing the model name.
        double rowPadding = _modelChart ? 0 : tiny ? 4 : 6;
        double inset = (tiny ? 14 : 20) - rowPadding, gap = expanded ? 8 : 12;
        UsageContent.Margin = new Thickness(inset, 0, inset, tiny ? 8 : 10);
        bool incomplete = result.IncompleteProviders.Count > 0;
        TextBlock? Empty()
        {
            if (result.Rows.Count > 0) return null;
            var message = UI.Centered(incomplete ? Refreshing ? Loc.T("正在读取所选时段…", "Reading the selected period…") : Loc.T("所选应用的用量明细暂不可用", "Usage details for the selected apps are not available yet")
                : Loc.T("所选时段暂无用量记录", "No usage records in the selected period"), 12, Look.Tertiary);
            message.HorizontalAlignment = HorizontalAlignment.Center; message.VerticalAlignment = VerticalAlignment.Center; Grid.SetRow(message, 1);
            return message;
        }
        if (_modelChart)
        {
            var chart = ModelTrendChart(result, ModelRange);
            if (Empty() is { } none) chart.Children.Add(none);
            UsageContent.Children.Add(chart);
            return;
        }
        string[] FormatValues(TokenTotals t, CostSummary cost) => expanded
            ? [UI.Number(t.Input), UI.Number(t.CacheWrite), UI.Number(t.CacheRead), UI.Number(t.Output), UI.Number(t.Total), UI.Cost(cost)]
            : [UI.Number(t.Total), UI.Cost(cost)];

        void AttachLazyTip(FrameworkElement element, Func<object?> build)
        {
            element.ToolTip = "";
            bool built = false;
            element.ToolTipOpening += (_, e) =>
            {
                if (built) return;
                built = true;
                var content = build();
                if (content is null) { element.ToolTip = null; e.Handled = true; }
                else element.ToolTip = content;
            };
        }

        // Compute token totals and cost summary once per row (single pass, shared by cell display and lazy hover tooltips).
        var grandTotals = SumTokens(result.Entries);
        var grandCost = _app.Prices.Summarize(result.Entries);
        var totals = FormatValues(grandTotals, grandCost);
        // The selected applications whose totals are the previous run's (UsageLastSeen): their rows and the total are dimmed, and the
        // total's label says when they were read, until the new ones replace them.
        var restored = snapshots.Where(snapshot => snapshot.LastSeenAt is not null && snapshot.UsageAvailable && _modelApps.Contains(snapshot.Id)).ToList();
        var restoredIds = restored.Select(snapshot => snapshot.Id).ToHashSet();
        if (incomplete && result.Entries.Count == 0) totals = totals.Select(_ => "—").ToArray();
        double[] widths = expanded ? [compact ? 72 : 80, 0, ..Enumerable.Repeat(compact ? 52d : 56d, 4), compact ? 58 : 62, compact ? 64 : 78] : [84, 0, 84, 84];
        var rowTotals = new TokenTotals[result.Rows.Count];
        var values = new string[result.Rows.Count][];
        for (int i = 0; i < result.Rows.Count; i++)
        {
            var t = SumTokens(result.Rows[i].Entries);
            rowTotals[i] = t;
            values[i] = FormatValues(t, _app.Prices.Summarize(result.Rows[i].Entries));
        }
        var snapshotByProvider = new Dictionary<ProviderId, ProviderSnapshot>(snapshots.Count);
        foreach (var snap in snapshots) snapshotByProvider.TryAdd(snap.Id, snap);
        var headings = expanded
            ? new[] { Loc.T("输入", "Input"), Loc.T("缓存写入", "Cache write"), Loc.T("缓存读取", "Cache read"), Loc.T("输出", "Output"), Loc.T("Token 合计", "Total tokens"), Loc.T("费用 · USD", "Cost · USD") }
            : [Loc.T("Token 合计", "Total tokens"), Loc.T("费用 · USD", "Cost · USD")];
        for (int n = 0; n < totals.Length; n++)
        {
            // English headings are longer than the numbers under them; a column also fits its heading.
            widths[n + 2] = Math.Max(widths[n + 2], ModelTextWidth(headings[n], tiny ? 10 : 11, FontWeights.Normal));
            // Amounts such as $1,234.56 + give up model-name space, never numeric digits.
            foreach (var value in values.Select(row => row[n]).Append(totals[n]))
                widths[n + 2] = Math.Max(widths[n + 2], ModelTextWidth(value, font, FontWeights.SemiBold));
        }
        var panel = new Grid { Name = "ModelTable" };
        panel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(headerHeight + 1) });
        panel.RowDefinitions.Add(new RowDefinition()); panel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(totalHeight + 1) });
        // The figures lie in one block of their own at the right: a resize moves the block, and nothing inside it is laid out again.
        // Only the model name takes the change of width.
        double figuresWidth = widths.Skip(2).Sum() + gap * (widths.Length - 3);
        // A row and its cells by column: the app (its dot cell in a data row), the model, then each figure.
        (Grid Row, FrameworkElement[] Cells) Row(string app, string model, string[] numbers, bool header, bool total, ProviderId? provider = null)
        {
            double height = header ? headerHeight : total ? totalHeight : rowHeight;
            var row = new Grid { Height = height, Margin = new Thickness(rowPadding, 0, rowPadding, 0),
                Name = header ? "ModelHeader" : total ? "ModelTotal" : "ModelDataRow" };
            foreach (var width in new[] { new GridLength(widths[0]), new GridLength(gap), new GridLength(1, GridUnitType.Star), new GridLength(gap), new GridLength(figuresWidth) })
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
            var figures = new Grid();
            for (int i = 2; i < widths.Length; i++)
            {
                if (i > 2) figures.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(gap) });
                figures.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(widths[i]) });
            }
            Grid.SetColumn(figures, 4); row.Children.Add(figures);
            string[] labels = [app, model, ..numbers];
            var cells = new FrameworkElement[labels.Length];
            for (int i = 0; i < labels.Length; i++)
            {
                var text = UI.Centered(labels[i], header ? tiny ? 10 : 11 : font,
                    header || total && i < 2 ? Look.Tertiary : i == 1 || i >= 2 && i < widths.Length - 2 && !total ? Look.Secondary : Look.Primary,
                    !header && (total && i >= 2 || !total && i == 0 || i == widths.Length - 1) ? FontWeights.SemiBold : FontWeights.Normal);
                text.TextAlignment = i >= 2 ? TextAlignment.Right : TextAlignment.Left;
                FrameworkElement cell = text;
                if (i == 0 && provider is { } id)
                {
                    cell = new CapDot(text, UI.Brush(StatisticsTheme(id)), 7, 13);
                    // A name cut off by its ellipsis shows in full on hover; one that fits shows no tooltip.
                    text.ToolTip = labels[i];
                    text.ToolTipOpening += (_, e) => { if (!UI.IsCut(text)) e.Handled = true; };
                }
                cells[i] = cell;
                if (i < 2) { Grid.SetColumn(cell, i * 2); row.Children.Add(cell); }
                else { Grid.SetColumn(cell, (i - 2) * 2); figures.Children.Add(cell); }
            }
            return (row, cells);
        }
        panel.Children.Add(new Border { Child = Row(Loc.T("应用", "App"), Loc.T("模型", "Model"), headings, true, false).Row, BorderBrush = UI.Brush(Look.Hairline), BorderThickness = new Thickness(0, 0, 0, 1) });
        var list = new RowsInView();
        for (int i = 0; i < result.Rows.Count; i++)
        {
            var record = result.Rows[i];
            var rowTotal = rowTotals[i];
            var sourceSnapshot = snapshotByProvider.GetValueOrDefault(record.Provider);
            var (row, cells) = Row(AppPresets.Name(record.Provider), record.Model, values[i], false, false, record.Provider);
            // The model name shows the unit prices lazily on hover; the app name, inside its dot cell, shows its full name only when cut off (Row).
            AttachLazyTip(cells[1], () => PriceBreakdown(record, sourceSnapshot));
            if (expanded)
            {
                AttachLazyTip(cells[2], () => rowTotal.Input.ToString("N0"));
                AttachLazyTip(cells[3], () => rowTotal.CacheWrite.ToString("N0"));
                AttachLazyTip(cells[4], () => rowTotal.CacheRead.ToString("N0"));
                AttachLazyTip(cells[5], () => rowTotal.Output.ToString("N0"));
                AttachLazyTip(cells[6], () => rowTotal.Total.ToString("N0"));
            }
            else
            {
                AttachLazyTip(cells[2], () => TokenBreakdown(rowTotal));
            }
            // Its height is given, so the list places it without laying it out (RowsInView).
            double divider = i > 0 ? 1 : 0;
            var item = new Border { Child = row, Height = rowHeight + divider, Background = Brushes.Transparent, BorderBrush = UI.Brush(Look.Hex("rowDivider")), BorderThickness = new Thickness(0, divider, 0, 0) };
            item.MouseEnter += (_, _) => item.Background = UI.Brush(Look.Hex("rowHover")); item.MouseLeave += (_, _) => item.Background = Brushes.Transparent;
            if (restoredIds.Contains(record.Provider)) row.Opacity = UsageLastSeen.Dimmed;
            list.Children.Add(item);
        }
        // Focusable so the arrow keys scroll the list; an outline around the whole list would only add noise.
        var scroll = new ScrollViewer { Content = list, Style = (Style)FindResource("ModelScrollViewer"), Focusable = true, FocusVisualStyle = null };
        _modelScroll = scroll;
        var offset = _modelScrollOffset;
        scroll.Loaded += (_, _) => scroll.ScrollToVerticalOffset(offset);
        Grid.SetRow(scroll, 1); panel.Children.Add(scroll);
        if (Empty() is { } empty) panel.Children.Add(empty);
        string selected = _modelApps.SetEquals(Settings.StatisticsProviders) ? Loc.T("全部", "All") : _modelApps.Count == 1 ? AppPresets.Name(_modelApps.Single()) : Loc.T($"{_modelApps.Count} 个应用", Loc.Count(_modelApps.Count, "app", "apps"));
        string summary = $"{selected} · {ModelPeriodLabel} · " + Loc.T($"{result.Rows.Count} 项", Loc.Count(result.Rows.Count, "item", "items"));
        var (totalRow, totalCells) = Row(incomplete ? Loc.T("已知合计", "Known total") : Loc.T("合计", "Total"), summary, totals, false, true);
        string missing = incomplete ? Loc.T("部分明细尚未读取完整：", "Some details are not fully read yet: ") + string.Join(Loc.T("、", ", "), result.IncompleteProviders.Select(AppPresets.Name)) : "";
        // The label cells explain only an incomplete total; otherwise the visible summary says it all.
        string? totalTip = incomplete ? missing : null;
        if (restored.Count > 0)
            totalTip = (totalTip is null ? "" : totalTip + "\n") + string.Join("\n", restored.Select(snapshot => AppPresets.Name(snapshot.Id) + " · " + snapshot.UsageNote));
        totalRow.ToolTip = totalTip;
        totalCells[0].ToolTip = totalTip;
        totalCells[1].ToolTip = totalTip;
        // Figures shown as "—" are not known yet, so their tooltips say why instead of giving a count of zero.
        if (incomplete && result.Entries.Count == 0)
        {
            for (int column = 2; column < totalCells.Length; column++) totalCells[column].ToolTip = missing;
        }
        else
        {
            if (expanded)
            {
                AttachLazyTip(totalCells[2], () => grandTotals.Input.ToString("N0"));
                AttachLazyTip(totalCells[3], () => grandTotals.CacheWrite.ToString("N0"));
                AttachLazyTip(totalCells[4], () => grandTotals.CacheRead.ToString("N0"));
                AttachLazyTip(totalCells[5], () => grandTotals.Output.ToString("N0"));
                AttachLazyTip(totalCells[6], () => grandTotals.Total.ToString("N0"));
            }
            else
            {
                AttachLazyTip(totalCells[2], () => TokenBreakdown(grandTotals));
            }
            AttachLazyTip(totalCells[^1], () =>
            {
                var note = UI.CostNote(grandCost, _app.Prices);
                return incomplete && result.Entries.Count > 0 ? (note is not null ? note + "\n" + missing : missing) : note;
            });
        }
        if (restored.Count > 0) totalRow.Opacity = UsageLastSeen.Dimmed;
        var footer = new Border { Child = totalRow, BorderBrush = UI.Brush(Look.Outline), BorderThickness = new Thickness(0, 1, 0, 0) };
        Grid.SetRow(footer, 2); panel.Children.Add(footer);
        UsageContent.Children.Add(panel);
    }

    // The usage trend in place of the table: a head with the peak and the day/hour and Tokens/Cost switches, and the bars filling the rest. Each
    // selected application is a part of every bar, in its own colour, in the order of the statistics settings from the bottom.
    private Grid ModelTrendChart(ModelUsageResult result, UsageDateRange range)
    {
        var series = Settings.StatisticsProviders.Where(_modelApps.Contains).Select(id => new UsageTrendSeries(AppPresets.Name(id), StatisticsTheme(id),
            UsageTrend.Points(result.Rows.Where(row => row.Provider == id).SelectMany(row => row.Entries), range, _trendHourly, list => _app.Prices.Summarize(list)))).ToList();
        var totals = UsageTrend.Sum([.. series.Select(s => s.Points)]);
        var (peakTokens, peakCost, unpriced) = UsageTrend.Peak(totals);
        // Peak figure changes with the toggle so Tokens vs Cost is obvious even when daily shapes look alike.
        // A cost peak is only a confirmed amount when every record in the range could be priced.
        string amount = UI.Amount(new CostSummary(peakCost, peakCost > 0 ? 1 : 0, 0, 0));
        string peak = _trendCost
            ? unpriced == 0 ? Loc.T($"峰值 {amount}", $"Peak {amount}")
                : peakCost > 0 ? Loc.T($"已知峰值 {amount}", $"Known peak {amount}")
                : Loc.T("峰值未知", "Peak unknown")
            : Loc.T($"峰值 {UI.Number(peakTokens)}", $"Peak {UI.Number(peakTokens)}");
        var head = new Grid { Margin = new Thickness(0, 2, 0, 6) };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition());
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var title = UI.Centered(Loc.T("用量趋势", "Usage trend"), 11, Look.Tertiary);
        title.VerticalAlignment = VerticalAlignment.Center; head.Children.Add(title);
        var scale = UI.Centered(peak, 11, Look.Secondary);
        scale.HorizontalAlignment = HorizontalAlignment.Left; scale.VerticalAlignment = VerticalAlignment.Center;
        scale.Margin = new Thickness(10, 0, 8, 0); Grid.SetColumn(scale, 1); head.Children.Add(scale);
        var toggle = Segmented(
        [
            new(Loc.T("Token", "Tokens"), Loc.T("按 Token", "By tokens"), !_trendCost, () => { _trendCost = false; _usageHandover = Handover.Dissolve; RenderUsage(); }),
            new(Loc.T("费用", "Cost"), Loc.T("按费用", "By cost"), _trendCost, () => { _trendCost = true; _usageHandover = Handover.Dissolve; RenderUsage(); }),
        ], 11, 20, 8, centerText: true, glide: "trend");
        Grid.SetColumn(toggle, 4); head.Children.Add(toggle);
        var step = Segmented(
        [
            new(Loc.T("天", "Day"), Loc.T("按天", "By day"), !_trendHourly, () => { _trendHourly = false; _usageHandover = Handover.Dissolve; RenderUsage(); }),
            new(Loc.T("小时", "Hour"), Loc.T("按小时", "By hour"), _trendHourly, () => { _trendHourly = true; _usageHandover = Handover.Dissolve; RenderUsage(); }),
        ], 11, 20, 8, centerText: true, glide: "trend-step");
        Grid.SetColumn(step, 2); head.Children.Add(step);
        var graph = new UsageTrendGraph(series, totals, _trendCost, _trendHourly);
        Grid.SetRow(graph, 1);
        var block = new Grid { Name = "ModelChart" };
        block.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        block.RowDefinitions.Add(new RowDefinition());
        block.Children.Add(head);
        block.Children.Add(graph);
        return block;
    }
}

internal static class ModelDetails
{
    internal static void ClearStaticCaches() => MainWindow.ClearModelDetailsStaticCaches();
}
