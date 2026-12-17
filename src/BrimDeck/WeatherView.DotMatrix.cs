using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using BrimDeck.Core;

namespace BrimDeck;

// Dot-matrix weather page layout (inspired by jiuyang5354/bilibili-margin and 21st "Weather Widget" by vijayksingh, MIT; see ThirdPartyNotices.txt).
internal sealed partial class WeatherView
{
    private enum DotRightMode { Forecast, Details, Warning }
    private static readonly FontFamily MonoFont = new("Cascadia Mono, Consolas, Courier New");
    private WeatherDotSkyCanvas? _dotSkyCanvas;
    private Border? _dotSkyCard;
    private TextBlock? _dotClockText;
    private TextBlock? _dotLiveLabel;
    private DispatcherTimer? _dotClockTimer;
    private WeatherDotPalette? _dotPalette;
    private DotRightMode _dotMode = DotRightMode.Forecast;
    private CancellationTokenSource? _dotTerrainCts;
    private string _dotTerrainInFlightKey = "";
    private long _dotTerrainRequestId;
    private string _dotTerrainBackoffKey = "";
    private int _dotTerrainFailures;
    private DateTimeOffset _dotTerrainRetryAfterUtc = DateTimeOffset.MinValue;

    private bool IsDotMatrixStyle => Prefs.Style == WeatherViewStyle.DotMatrix;

    private void PauseDotMatrix()
    {
        _dotSkyCanvas?.SetPaused(true);
        _dotClockTimer?.Stop();
    }

    private void ResumeDotMatrix()
    {
        if (!IsDotMatrixStyle || _snapshot is null || !IsVisible || Frozen) return;
        _dotSkyCanvas?.SetPaused(false);
        if (_dotClockTimer is not null && !_dotClockTimer.IsEnabled) _dotClockTimer.Start();
        RefreshDotClock();
    }

    private void ReleaseDotMatrix()
    {
        _dotSkyCanvas?.Stop();
        _dotSkyCanvas = null;
        _dotSkyCard = null;
        if (_dotTerrainCts is not null)
        {
            _dotTerrainCts.Cancel();
            _dotTerrainCts.Dispose();
            _dotTerrainCts = null;
        }
        _dotTerrainInFlightKey = "";
        _dotTerrainRequestId++;
        _dotTerrainBackoffKey = "";
        _dotTerrainFailures = 0;
        _dotTerrainRetryAfterUtc = DateTimeOffset.MinValue;
        if (_dotClockTimer is not null)
        {
            _dotClockTimer.Stop();
            _dotClockTimer.Tick -= DotClockTick;
            _dotClockTimer = null;
        }
        _dotClockText = null;
        _dotLiveLabel = null;
        _dotPalette = null;
    }

    private WeatherDotPalette CurrentDotPalette() => WeatherDotPalette.For(Look, _deck.ExpandedSurfaceOpacity);

    private void RefreshDotClock()
    {
        if (!IsDotMatrixStyle || _dotClockText is null || _snapshot is not { } snap) return;
        var now = Now(snap);
        bool showClock = WeatherDotSky.ShouldShowCityClock(now, DateTimeOffset.Now.Offset);
        _dotClockText.Visibility = showClock ? Visibility.Visible : Visibility.Collapsed;
        if (_dotLiveLabel is not null) _dotLiveLabel.Margin = new Thickness(0, 0, showClock ? 5 : 0, 0);
        if (showClock) _dotClockText.Text = now.ToString("HH:mm", CultureInfo.InvariantCulture);
        if (_dotSkyCanvas is not null) SetDotSky(snap, now, _dotPalette ??= CurrentDotPalette());
    }

    private (double? Lat, double? Lon) ResolveDotCoords(WeatherSnapshot s)
    {
        if (WeatherTerrainAnalyzer.TryParseCoordsFromCityKey(s.CityKey, out double lat, out double lon))
            return (lat, lon);
        var city = ChosenCity ?? state.LocatedCity;
        if (city is not null && double.IsFinite(city.Latitude) && double.IsFinite(city.Longitude)
            && !(city.Latitude == 0 && city.Longitude == 0))
            return (city.Latitude, city.Longitude);
        return (null, null);
    }

    private WeatherTerrainProfile ResolveDotTerrain(WeatherSnapshot s, bool triggerDemFetch)
    {
        var (lat, lon) = ResolveDotCoords(s);
        WeatherTerrainDem? dem = null;
        if (lat is { } la && lon is { } lo)
        {
            dem = WeatherTerrainService.CachedDem(la, lo, out bool fresh);
            if (!fresh && triggerDemFetch && !Frozen && !WeatherData.Offline && Prefs.DotBackdrop != WeatherDotBackdropMode.Classic)
            {
                string gridKey = WeatherTerrainService.GridKey(la, lo);
                bool inFlight = string.Equals(_dotTerrainInFlightKey, gridKey, StringComparison.Ordinal);
                bool coolingDown = string.Equals(_dotTerrainBackoffKey, gridKey, StringComparison.Ordinal)
                    && DateTimeOffset.UtcNow < _dotTerrainRetryAfterUtc;
                if (!inFlight && !coolingDown)
                {
                    if (!string.Equals(_dotTerrainBackoffKey, gridKey, StringComparison.Ordinal))
                    {
                        _dotTerrainBackoffKey = "";
                        _dotTerrainFailures = 0;
                        _dotTerrainRetryAfterUtc = DateTimeOffset.MinValue;
                    }
                    _dotTerrainInFlightKey = gridKey;
                    long reqId = ++_dotTerrainRequestId;
                    _dotTerrainCts?.Cancel();
                    _dotTerrainCts?.Dispose();
                    _dotTerrainCts = new CancellationTokenSource();
                    var token = _dotTerrainCts.Token;
                    _ = FetchDotTerrainDemAsync(s, gridKey, reqId, la, lo, token);
                }
            }
        }
        return WeatherTerrainAnalyzer.Resolve(Prefs.DotBackdrop, s.Name, lat, lon, dem, s.Temperature, s.HumidityPercent);
    }

    private async Task FetchDotTerrainDemAsync(WeatherSnapshot snapshot, string gridKey, long reqId, double lat, double lon, CancellationToken token)
    {
        WeatherTerrainDem? dem = null;
        try
        {
            dem = await WeatherTerrainService.FetchDemAsync(lat, lon, token).ConfigureAwait(false);
        }
        finally
        {
            _ = Dispatcher.BeginInvoke(() =>
            {
                if (_dotTerrainRequestId == reqId && string.Equals(_dotTerrainInFlightKey, gridKey, StringComparison.Ordinal))
                {
                    _dotTerrainInFlightKey = "";
                    // A stale fallback can be displayed, but still needs a retry after the backoff.
                    WeatherTerrainService.CachedDem(lat, lon, out bool fresh);
                    if (fresh)
                    {
                        _dotTerrainBackoffKey = "";
                        _dotTerrainFailures = 0;
                        _dotTerrainRetryAfterUtc = DateTimeOffset.MinValue;
                    }
                    else if (!token.IsCancellationRequested)
                    {
                        _dotTerrainBackoffKey = gridKey;
                        _dotTerrainFailures = Math.Min(_dotTerrainFailures + 1, 4);
                        int delaySeconds = _dotTerrainFailures switch { 1 => 60, 2 => 180, 3 => 600, _ => 900 };
                        _dotTerrainRetryAfterUtc = DateTimeOffset.UtcNow.AddSeconds(delaySeconds);
                    }
                }
                if (dem is null || token.IsCancellationRequested || !IsDotMatrixStyle || _dotSkyCanvas is null || _snapshot is not { } current)
                    return;
                if (!ReferenceEquals(current, snapshot))
                {
                    var (curLat, curLon) = ResolveDotCoords(current);
                    if (curLat is not { } cla || curLon is not { } clo
                        || !string.Equals(WeatherTerrainService.GridKey(cla, clo), gridKey, StringComparison.Ordinal))
                        return;
                }
                SetDotSky(current, Now(current), _dotPalette ??= CurrentDotPalette(), triggerDemFetch: false);
            });
        }
    }

    private static string DotSkyTooltip(in WeatherTerrainProfile terrain)
        => Loc.T("点击切换预报与详情", "Click to toggle forecast and details") + " · " + terrain.Label(Loc.IsEnglish);

    // The sky for the city's hour now: the sun along the arc from today's sunrise to its sunset, the moon after, plus local terrain.
    private WeatherTerrainProfile SetDotSky(WeatherSnapshot s, DateTimeOffset now, WeatherDotPalette palette, bool triggerDemFetch = true)
    {
        var (rise, set, day) = DotSun(s, now);
        var phenomenon = WeatherPhenomenon.Resolve(s);
        var terrain = ResolveDotTerrain(s, triggerDemFetch);
        var scene = new WeatherSceneParams(phenomenon, now.Hour + now.Minute / 60.0, rise, set, day, WeatherDotSky.MoonAge(DateTimeOffset.UtcNow))
        {
            Terrain = terrain
        };
        _dotSkyCanvas!.SetState(scene, palette);
        if (_dotSkyCard is not null)
            _dotSkyCard.ToolTip = DotSkyTooltip(terrain);
        return terrain;
    }

    // Today's sunrise and sunset in hours of the city's day, and whether the sun is up now: between the two when the source gave
    // them, else as the source says (the arc then runs from 6:00 to 18:00).
    private static (double Rise, double Set, bool Day) DotSun(WeatherSnapshot s, DateTimeOffset now)
    {
        var (rise, set) = Sun(s, now.Date);
        if (rise is { } r && set is { } t && r.Date == now.Date && t.Date == now.Date && r < t)
            return (r.TimeOfDay.TotalHours, t.TimeOfDay.TotalHours, now.DateTime >= r && now.DateTime < t);
        return (6, 18, s.IsDay);
    }

    // Whether an hour slot is in the daytime: the hour's own sunrise and sunset, as the classic hours chart decides; "now" as the sky.
    private static bool DotSlotDay(WeatherSnapshot s, DateTimeOffset now, WeatherDotHourSlot slot)
        => slot.Time is { } time ? Daytime(s, time) : DotSun(s, now).Day;

    private void BuildDotMatrix(WeatherSnapshot s)
    {
        var palette = _dotPalette = CurrentDotPalette();
        var now = Now(s);

        var dotRoot = new Grid { Margin = new Thickness(0, 2, 0, 2) };
        dotRoot.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46, GridUnitType.Star) });
        dotRoot.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
        dotRoot.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(54, GridUnitType.Star) });

        // Left: recessed dot-matrix sky card + bottom temperature & condition overlay + optional top-left warning pill.
        var skyLayer = new Grid { ClipToBounds = true };
        double corner = Look.Corner(12);
        double borderThick = palette.IsPixel ? 2 : 1;
        skyLayer.SizeChanged += (_, e) =>
        {
            double r = Math.Max(0, corner - borderThick);
            skyLayer.Clip = new RectangleGeometry(new Rect(0, 0, e.NewSize.Width, e.NewSize.Height), r, r);
        };

        _dotSkyCanvas ??= new WeatherDotSkyCanvas(palette);
        if (_dotSkyCanvas.Parent is Panel oldParent) oldParent.Children.Remove(_dotSkyCanvas);
        var resolvedTerrain = SetDotSky(s, now, palette);
        _dotSkyCanvas.SetPaused(!IsVisible || Frozen);
        skyLayer.Children.Add(_dotSkyCanvas);

        // Interactive weather warning chip at top-left of the sky card (opens unified WarningPane on click/Enter/Space).
        var activeWarnings = WeatherText.Active(s.Warnings, now, s.FetchedAt);
        if (activeWarnings.Length == 0 && _dotMode == DotRightMode.Warning)
        {
            _dotMode = DotRightMode.Forecast;
            _warning = null;
        }
        if (activeWarnings.Length > 0)
        {
            var topWarn = activeWarnings[0];
            var topTone = WeatherText.Tone(topWarn);
            var chipBg = palette.WarnBg(topTone);
            var chipBorder = palette.WarnBorder(topTone);
            var chipInk = palette.WarnInk(topTone);
            var chipRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            string inkHex = chipInk is SolidColorBrush scb ? scb.Color.ToString(CultureInfo.InvariantCulture) : ToneColor(topTone);
            var warnGlyph = Line(WeatherIcons.WarningGlyph(WeatherText.WarningIcon(topWarn)), 11.5, inkHex, stroke: 1.85);
            warnGlyph.Margin = new Thickness(0, 0, 5, 0);
            chipRow.Children.Add(warnGlyph);

            string chipName = WeatherText.WarningName(topWarn);
            string chipCount = WeatherText.WarningCount(activeWarnings.Length);
            chipRow.Children.Add(new TextBlock
            {
                Text = chipName.Length > 0 ? chipName : Loc.T("气象预警", "Weather alert"),
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = chipInk,
                MaxWidth = activeWarnings.Length > 1 ? 140 : 176,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            });
            if (activeWarnings.Length > 1)
            {
                chipRow.Children.Add(new TextBlock
                {
                    Text = chipCount,
                    FontSize = 10,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = chipInk,
                    Opacity = 0.88,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(1, 0, 4, 0)
                });
                int extraDots = Math.Min(activeWarnings.Length - 1, 3);
                for (int i = 1; i <= extraDots; i++)
                {
                    chipRow.Children.Add(new Ellipse
                    {
                        Width = 4.5,
                        Height = 4.5,
                        Fill = palette.WarnBorder(WeatherText.Tone(activeWarnings[i])),
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(1.5, 0, 0, 0)
                    });
                }
            }

            bool warnOpen = _dotMode == DotRightMode.Warning;
            var warnPill = new Border
            {
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(10, 8, 10, 0),
                Padding = new Thickness(7, 3, 8, 3),
                CornerRadius = new CornerRadius(Look.Corner(6)),
                Background = chipBg,
                BorderBrush = chipBorder,
                BorderThickness = new Thickness(warnOpen ? 1.5 : 1),
                Cursor = Cursors.Hand,
                Focusable = true,
                Child = chipRow,
                ToolTip = activeWarnings.Length > 1
                    ? string.Join("\n", activeWarnings.Select(WeatherText.WarningName))
                    : (topWarn.Text.Length > 0 ? topWarn.Text : chipName)
            };
            System.Windows.Automation.AutomationProperties.SetName(warnPill, chipName + chipCount + " · " + Loc.T("查看预警详情", "View warning details"));
            void ToggleWarnChip(bool fromKeyboard)
            {
                if (_dotMode == DotRightMode.Warning) { _dotMode = DotRightMode.Forecast; _warning = null; _pendingWarningFocus = null; }
                else { _dotMode = DotRightMode.Warning; _warning = 0; _pendingWarningFocus = fromKeyboard ? "back" : null; }
                Show(force: true);
            }
            warnPill.MouseLeftButtonUp += (_, e) => { ToggleWarnChip(fromKeyboard: false); e.Handled = true; };
            warnPill.KeyDown += (_, e) => { if (e.Key is Key.Enter or Key.Space) { ToggleWarnChip(fromKeyboard: true); e.Handled = true; } };
            skyLayer.Children.Add(warnPill);
        }

        // Bottom overlay: pixel-art temperature + condition text.
        var bottomOverlay = new DockPanel
        {
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(12, 0, 12, 9),
            LastChildFill = false,
            IsHitTestVisible = false
        };
        double tempBlock = _height < 180 ? 2.6 : _width >= 740 ? 3.8 : 3.2;
        var tempText = WeatherText.Degree(s.Temperature, Unit) ?? "--";
        var tempElement = new PixelTempElement(tempText, tempBlock, palette.Primary)
        {
            VerticalAlignment = VerticalAlignment.Bottom
        };
        DockPanel.SetDock(tempElement, Dock.Left);
        bottomOverlay.Children.Add(tempElement);

        string cond = WeatherText.Condition(s);
        var condText = new TextBlock
        {
            Text = cond,
            FontSize = 13,
            FontWeight = FontWeights.Medium,
            Foreground = palette.Primary,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(8, 0, 0, 1),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        DockPanel.SetDock(condText, Dock.Right);
        bottomOverlay.Children.Add(condText);
        skyLayer.Children.Add(bottomOverlay);

        var skyCard = new Border
        {
            Child = skyLayer,
            CornerRadius = new CornerRadius(corner),
            Background = palette.WellBg,
            BorderBrush = palette.WellBorder,
            BorderThickness = new Thickness(borderThick),
            ClipToBounds = true,
            Cursor = Cursors.Hand,
            ToolTip = DotSkyTooltip(resolvedTerrain)
        };
        _dotSkyCard = skyCard;
        skyCard.Focusable = true;
        System.Windows.Automation.AutomationProperties.SetName(skyCard, Loc.T("点阵天空天气视图", "Dot-matrix weather sky"));
        void ToggleSkyCard()
        {
            if (_dotMode == DotRightMode.Warning) { _dotMode = DotRightMode.Forecast; _warning = null; }
            else _dotMode = _dotMode == DotRightMode.Details ? DotRightMode.Forecast : DotRightMode.Details;
            Show(force: true);
        }
        skyCard.MouseLeftButtonUp += (_, e) => { ToggleSkyCard(); e.Handled = true; };
        skyCard.KeyDown += (_, e) => { if (e.Key is Key.Enter or Key.Space) { ToggleSkyCard(); e.Handled = true; } };
        Grid.SetColumn(skyCard, 0);
        dotRoot.Children.Add(skyCard);

        // Right column: unified WarningPane, Details, or parametric Forecast.
        double rightWidth = Math.Max(200, (_width - 16) * 0.54);
        FrameworkElement rightContent;
        if (_dotMode == DotRightMode.Warning && activeWarnings.Length > 0)
        {
            rightContent = BuildWarningPane(activeWarnings, now, () => { _dotMode = DotRightMode.Forecast; _warning = null; Show(force: true); });
        }
        else if (_dotMode == DotRightMode.Details)
        {
            var detailsHost = new Grid();
            detailsHost.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            detailsHost.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            var topBar = BuildDotHeader(s, now, palette, rightWidth);
            topBar.Margin = new Thickness(0, 0, 0, 6);
            detailsHost.Children.Add(topBar);
            var details = Details(s, rightWidth, Math.Max(80, _height - 48));
            Grid.SetRow(details, 1);
            detailsHost.Children.Add(details);
            rightContent = detailsHost;
        }
        else
        {
            // Hourly strip (5-8 slots) fits down to compact panel heights (~170+ DIP, inner _height >= 112) via compact metrics;
            // below 112 DIP Row 1 collapses cleanly so no empty middle gap ever appears.
            int hourCount = _width < 480 ? 5 : _width >= 820 ? 8 : 6;
            var slots = WeatherDotSky.SelectHourlySlots(s, now, hourCount, stepHours: 3, nowLabel: Loc.T("现在", "Now"));
            bool showHours = _height >= 112 && slots.Length > 0;
            bool compactHeight = _height < 155;

            var forecastPanel = new Grid();
            forecastPanel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            forecastPanel.RowDefinitions.Add(new RowDefinition { Height = showHours ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
            forecastPanel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            forecastPanel.RowDefinitions.Add(new RowDefinition { Height = showHours ? GridLength.Auto : new GridLength(1, GridUnitType.Star) });

            var header = BuildDotHeader(s, now, palette, rightWidth);
            Grid.SetRow(header, 0);
            forecastPanel.Children.Add(header);

            if (showHours)
            {
                var hoursGrid = new UniformGrid
                {
                    Rows = 1,
                    Columns = Math.Max(1, slots.Length),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = compactHeight ? new Thickness(0, 2, 0, 2) : new Thickness(0, 4, 0, 4)
                };
                double hourLabelSize = compactHeight ? 9.5 : 10.5;
                double hourLabelBottom = compactHeight ? 2 : 5;
                double hourGlyphSize = compactHeight ? 13 : 16;
                double hourGlyphBottom = compactHeight ? 3 : 6;
                double hourTempBlock = compactHeight ? 1.45 : (_width < 500 ? 1.6 : 1.85);
                foreach (var slot in slots)
                {
                    var col = new StackPanel
                    {
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    col.Children.Add(new TextBlock
                    {
                        Text = slot.Label,
                        FontFamily = MonoFont,
                        FontSize = hourLabelSize,
                        Foreground = palette.TimeInk,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        Margin = new Thickness(0, 0, 0, hourLabelBottom)
                    });
                    bool slotDay = DotSlotDay(s, now, slot);
                    var slotPhen = slot.Phenomenon;
                    col.Children.Add(new WeatherDotGlyph(slotPhen, slotDay, palette)
                    {
                        Width = hourGlyphSize,
                        Height = hourGlyphSize,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        Margin = new Thickness(0, 0, 0, hourGlyphBottom)
                    });
                    string slotDeg = WeatherText.Degree(slot.Temp, Unit) ?? "--";
                    col.Children.Add(new PixelTempElement(slotDeg, hourTempBlock, palette.Primary)
                    {
                        HorizontalAlignment = HorizontalAlignment.Center
                    });

                    var tipParts = new List<string>(4) { $"{slot.Label}: {slotDeg}" };
                    if (slot.Code is { } hc) tipParts.Add(WeatherText.Condition(hc, slotDay));
                    if (slot.RainProb is { } hrp) tipParts.Add(Loc.T($"降水 {hrp}%", $"Rain {hrp}%"));
                    if (slot.WindKmh is { } hw && double.IsFinite(hw) && WeatherText.WindStrength(hw, null, Prefs.Wind) is { } hwText) tipParts.Add(hwText);
                    col.ToolTip = string.Join(" · ", tipParts);

                    hoursGrid.Children.Add(col);
                }
                Grid.SetRow(hoursGrid, 1);
                forecastPanel.Children.Add(hoursGrid);
            }

            // Daily forecast rows with discrete segmented temperature range bars.
            int maxDays = _height < 155 ? 2 : _height >= 265 ? 4 : 3;
            var dailyPlan = WeatherDotSky.SelectDailyRows(
                s, now, maxDays,
                todayLabel: Loc.T("今天", "Today"),
                tomorrowLabel: Loc.T("明天", "Tmrw"),
                weekdayFormatter: FormatDotWeekday);

            if (showHours && dailyPlan.Rows.Length > 0)
            {
                var divider = new Border
                {
                    Height = 1,
                    Background = palette.Divider,
                    Margin = compactHeight ? new Thickness(0, 1, 0, 3) : new Thickness(0, 2, 0, 5)
                };
                Grid.SetRow(divider, 2);
                forecastPanel.Children.Add(divider);
            }

            if (dailyPlan.Rows.Length > 0)
            {
                var daysStack = new StackPanel { VerticalAlignment = showHours ? VerticalAlignment.Bottom : VerticalAlignment.Center };
                double dayMarginY = compactHeight ? 1 : (_height < 195 ? 1.5 : 2.5);
                double barHeight = compactHeight ? 10 : 12;
                foreach (var day in dailyPlan.Rows)
                {
                    var row = new Grid { Margin = new Thickness(0, dayMarginY, 0, dayMarginY) };
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Loc.IsEnglish ? 42 : 34) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });

                    var nameText = new TextBlock
                    {
                        Text = day.Label,
                        FontSize = 11.5,
                        FontWeight = FontWeights.Medium,
                        Foreground = palette.Primary,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    Grid.SetColumn(nameText, 0);
                    row.Children.Add(nameText);

                    var dayPhen = day.Phenomenon;
                    var glyph = new WeatherDotGlyph(dayPhen, day: true, palette)
                    {
                        Width = 14,
                        Height = 14,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    Grid.SetColumn(glyph, 1);
                    row.Children.Add(glyph);

                    string lowLabel = WeatherText.Degree(day.Low, Unit) ?? $"{day.Low:0}°";
                    var lowText = new TextBlock
                    {
                        Text = lowLabel,
                        FontSize = 11.5,
                        Foreground = palette.Secondary,
                        TextAlignment = TextAlignment.Right,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    Grid.SetColumn(lowText, 2);
                    row.Children.Add(lowText);

                    var bar = new WeatherDotRangeBar(
                        dailyPlan.ScaleLow,
                        dailyPlan.Span,
                        day.Low,
                        day.High,
                        day.IsToday ? s.Temperature : null,
                        dayPhen,
                        palette)
                    {
                        Height = barHeight,
                        Margin = new Thickness(10, 0, 10, 0),
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    Grid.SetColumn(bar, 3);
                    row.Children.Add(bar);

                    string highLabel = WeatherText.Degree(day.High, Unit) ?? $"{day.High:0}°";
                    var highText = new TextBlock
                    {
                        Text = highLabel,
                        FontSize = 11.5,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = palette.Primary,
                        TextAlignment = TextAlignment.Right,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    Grid.SetColumn(highText, 4);
                    row.Children.Add(highText);

                    var dTip = new List<string>(3) { $"{day.Label}: {lowLabel} ~ {highLabel}" };
                    if (day.Code is { } dc) dTip.Add(WeatherText.Condition(dc, true));
                    if (day.RainProb is { } drp) dTip.Add(Loc.T($"降水 {drp}%", $"Rain {drp}%"));
                    row.ToolTip = string.Join(" · ", dTip);

                    daysStack.Children.Add(row);
                }
                Grid.SetRow(daysStack, 3);
                forecastPanel.Children.Add(daysStack);
            }
            rightContent = forecastPanel;
        }

        Grid.SetColumn(rightContent, 2);
        dotRoot.Children.Add(rightContent);
        Children.Add(dotRoot);

        _dotClockTimer ??= new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(15) };
        _dotClockTimer.Tick -= DotClockTick;
        _dotClockTimer.Tick += DotClockTick;
        if (IsVisible && !Frozen && !_dotClockTimer.IsEnabled) _dotClockTimer.Start();
    }

    private void DotClockTick(object? sender, EventArgs e) => RefreshDotClock();

    private DockPanel BuildDotHeader(WeatherSnapshot s, DateTimeOffset now, WeatherDotPalette palette, double rightWidth)
    {
        var header = new DockPanel { LastChildFill = true };
        var liveRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(8, 2, 0, 0)
        };
        bool stale = Outdated(s);
        bool showClock = WeatherDotSky.ShouldShowCityClock(now, DateTimeOffset.Now.Offset);
        var liveLed = new Ellipse { Width = 6, Height = 6, Fill = stale ? palette.StaleLed : palette.LiveLed };
        var liveHalo = new Border
        {
            Width = 10,
            Height = 10,
            CornerRadius = new CornerRadius(5),
            Background = stale ? palette.StaleHalo : palette.LiveHalo,
            Child = liveLed,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 5, 0)
        };
        _dotLiveLabel = new TextBlock
        {
            Text = stale ? Loc.T("缓存", "Cached") : "Live",
            FontFamily = MonoFont,
            FontSize = 10.5,
            Foreground = palette.Secondary,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, showClock ? 5 : 0, 0)
        };
        _dotClockText = new TextBlock
        {
            Text = showClock ? now.ToString("HH:mm", CultureInfo.InvariantCulture) : "",
            Visibility = showClock ? Visibility.Visible : Visibility.Collapsed,
            FontFamily = MonoFont,
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = palette.Primary,
            VerticalAlignment = VerticalAlignment.Center
        };
        string sourceText = (s.Sources.GetValueOrDefault("Daily") is { Length: > 0 } daily ? daily : s.Sources.GetValueOrDefault("Hourly") is { Length: > 0 } hourly ? hourly : s.Sources.GetValueOrDefault("Current") ?? "")
            .Split(" + ", StringSplitOptions.TrimEntries)[0];
        string liveTip = sourceText.Length > 0
            ? Loc.T($"{sourceText} · 更新于 {s.FetchedAt.ToLocalTime():HH:mm}", $"{sourceText} · Updated {s.FetchedAt.ToLocalTime():HH:mm}")
            : Loc.T($"更新于 {s.FetchedAt.ToLocalTime():HH:mm}", $"Updated {s.FetchedAt.ToLocalTime():HH:mm}");
        _dotLiveLabel.ToolTip = _dotClockText.ToolTip = liveTip;
        liveRow.Children.Add(liveHalo);
        liveRow.Children.Add(_dotLiveLabel);
        liveRow.Children.Add(_dotClockText);
        DockPanel.SetDock(liveRow, Dock.Right);
        header.Children.Add(liveRow);

        var placeStack = new StackPanel();
        _place = Place(s, Math.Max(120, rightWidth - 88));
        _place.Margin = new Thickness(-6, -2, 0, 0);
        _place.HorizontalAlignment = HorizontalAlignment.Left;
        placeStack.Children.Add(_place);

        var parts = new List<string>(4);
        if (s.FeelsLike is { } fl && double.IsFinite(fl) && WeatherText.Degree(fl, Unit) is { } flText)
            parts.Add(Loc.T($"体感 {flText}", $"Feels {flText}"));
        int? rainPct = CurrentRainProbability(s, now);
        if (rainPct is { } rp)
            parts.Add(Loc.T($"降水 {rp}%", $"Rain {rp}%"));
        else if (s.HumidityPercent is { } hum)
            parts.Add(Loc.T($"湿度 {hum}%", $"Humidity {hum}%"));
        if (s.WindKmh is { } wind && double.IsFinite(wind) && WeatherText.WindStrength(wind, null, Prefs.Wind) is { } windText)
            parts.Add(windText);
        if (s.Aqi is { } aqi && _width >= 600)
            parts.Add($"AQI {aqi}");

        placeStack.Children.Add(new TextBlock
        {
            Text = parts.Count > 0 ? string.Join(" · ", parts) : "",
            FontSize = 11.5,
            Foreground = palette.Secondary,
            Margin = new Thickness(0, 1, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        header.Children.Add(placeStack);
        return header;
    }

    private static int? CurrentRainProbability(WeatherSnapshot s, DateTimeOffset now)
    {
        int? best = null;
        double bestDiff = double.MaxValue;
        foreach (var h in s.Hours)
        {
            if (h.RainProb is not { } rp || string.IsNullOrWhiteSpace(h.Time)) continue;
            if (!DateTime.TryParseExact(h.Time, "yyyy-MM-ddTHH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)
                && !DateTime.TryParse(h.Time, CultureInfo.InvariantCulture, DateTimeStyles.None, out dt))
                continue;
            double diff = Math.Abs((dt - now.DateTime).TotalMinutes);
            if (diff < bestDiff && diff <= 90)
            {
                bestDiff = diff;
                best = rp;
            }
        }
        return best;
    }

    private static string FormatDotWeekday(DayOfWeek day) => day switch
    {
        DayOfWeek.Monday => Loc.T("周一", "Mon"),
        DayOfWeek.Tuesday => Loc.T("周二", "Tue"),
        DayOfWeek.Wednesday => Loc.T("周三", "Wed"),
        DayOfWeek.Thursday => Loc.T("周四", "Thu"),
        DayOfWeek.Friday => Loc.T("周五", "Fri"),
        DayOfWeek.Saturday => Loc.T("周六", "Sat"),
        _ => Loc.T("周日", "Sun")
    };
}
