using System.Windows;
using System.Windows.Controls;
using BrimDeck.Core;
using BrimDeck.Core.Notices;
namespace BrimDeck;

// The weather page's place in the panel (WeatherView draws it), and the collapsed weather part (CompactWeatherBadge), which reads
// the background reading (WeatherLive).
public partial class MainWindow
{
    private WeatherView? _weatherView;
    private WeatherLive? _liveWeather;
    private System.Windows.Threading.DispatcherTimer? _weatherRelease;
    private DateTime? _weatherHiddenSince;

    // source is the view that changed the city: it fetches the new one itself. Other views, and changes in the settings, fetch again.
    internal void WeatherSelectionChanged(WeatherView? source = null)
    {
        var previous = _liveWeather;
        UpdateWeatherDemand();
        if (previous != _liveWeather)
        {
            // Expanded, the row is not built again; the badge is drawn when the panel collapses (CompactWeatherChanged).
            if (_expanded) _compactWeatherDirty = true;
            else if (IsVisible) RenderCompact();
        }
        if (_weatherView is { } view && !ReferenceEquals(view, source) && IsVisible) view.ReloadSettings();
    }

    // The background reading runs while something uses it: the collapsed part showing the weather, either alert (WeatherNotices),
    // or, in the smooth memory mode, the weather page kept up to date. With none of them nothing is read or located.
    private void UpdateWeatherDemand()
    {
        var settings = _app.Settings;
        bool badge = IsVisible && !IsSuppressed && Settings.ShowsWeather(EffectiveStyle);
        bool alerts = settings.NoticesEnabled && (settings.Weather.Warnings || settings.Weather.RainAlerts);
        bool page = settings.MemoryMode == MemoryMode.Smooth && settings.WeatherPage;
        var key = !_app.Exiting && !_preview && IsLoaded && !WeatherData.Offline && (badge || alerts || page)
            ? WeatherSelection(settings) : null;
        if (_liveWeather?.Key == key) return;
        _liveWeather?.Release(CompactWeatherChanged);
        var app = _app;
        _liveWeather = key is null ? null : WeatherLive.Acquire(key, () => app.Settings.Weather, CompactWeatherChanged);
    }

    private static WeatherLive.Selection? WeatherSelection(DeckSettings settings)
    {
        var city = settings.WeatherCities.ElementAtOrDefault(settings.WeatherSelected);
        // No city chosen means the current location.
        if (city is null && !settings.Weather.UseLocation) return null;
        var source = settings.Weather.SourceFor(city);
        return new(city, source, source == "hefeng" ? settings.Weather.HeFengHost : "", source == "hefeng" ? HeFengMonitor.Generation : 0);
    }

    private void WeatherVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        _weatherHiddenSince = _weatherView?.IsVisible == false ? DateTime.UtcNow : null;
        ScheduleWeatherRelease();
    }

    internal void ScheduleWeatherRelease()
    {
        _weatherRelease?.Stop();
        // The smooth mode keeps the page's view for as long as the page is on (a page switched off is let go in every mode,
        // MainWindow.ReleaseHiddenPages); the others let it go a while after it was last shown.
        if (_weatherHiddenSince is not { } hidden || _app.Exiting || Settings.MemoryMode == MemoryMode.Smooth) return;
        _weatherRelease ??= new(System.Windows.Threading.DispatcherPriority.ApplicationIdle, Dispatcher);
        _weatherRelease.Tick -= ReleaseWeatherTick;
        _weatherRelease.Tick += ReleaseWeatherTick;
        var remaining = hidden + _app.MemoryPlan.ReleaseAfter - DateTime.UtcNow;
        _weatherRelease.Interval = remaining > TimeSpan.Zero ? remaining : TimeSpan.FromMilliseconds(1);
        _weatherRelease.Start();
    }

    private void ReleaseWeatherTick(object? sender, EventArgs args)
    {
        _weatherRelease?.Stop();
        if (_weatherView?.IsVisible == false && ReleaseWeatherView()) _app.WeatherReleased();
    }

    private bool ReleaseWeatherView()
    {
        _weatherRelease?.Stop();
        _weatherHiddenSince = null;
        if (_weatherView is null) return false;
        _weatherView.IsVisibleChanged -= WeatherVisibilityChanged;
        _weatherView.Release();
        WeatherContent.Children.Clear();
        _weatherView = null;
        return true;
    }

#if MEM_BENCH
    internal void BenchReleaseHiddenTransientViews()
    {
        if (_weatherView?.IsVisible == false) ReleaseWeatherView();
        if (_agenda?.IsVisible == false) ReleaseAgendaPage();
    }
#endif

    private void CompactWeatherChanged() => Dispatcher.InvokeAsync(() =>
    {
        if (_expanded) { _compactWeatherDirty = true; return; }   // 展开时不重绘收起态，记下待收起补画
        if (IsVisible && Settings.ShowsWeather(EffectiveStyle)) RenderCompact();
    });

    // Whether this panel's collapsed row shows the weather part (what the background reading reads the current conditions for).
    internal bool ShowsWeatherBadge => Settings.ShowsWeather(EffectiveStyle);

    // A reading the README renderer shows in place of the background one, which it never fetches.
    internal WeatherLive.Reading? ReadingShown { get; set; }

    private FrameworkElement? CompactWeather(double scale)
    {
        if (!Settings.ShowsWeather(EffectiveStyle)) return null;
        var reading = ReadingShown ?? _liveWeather?.Displayed;
        // The settings preview releases the live reader but can still show its last valid reading.
        if (reading is null && _preview && WeatherSelection(_app.Settings) is { } key)
            reading = WeatherLive.ForPreview(key);
        if (reading is null) return null;
        var phen = WeatherPhenomenon.Resolve(reading.Code, windKmh: reading.WindKmh, tempC: reading.Temperature, feelsLikeC: reading.Feels);
        var badge = CompactWeatherBadge.Build(reading.Name, reading.Temperature, reading.Feels, reading.Code, reading.Day, Settings.Weather, scale, Look.Primary, Look.Secondary, WeatherInks.For(Look),
            System.Windows.Media.VisualTreeHelper.GetDpi(this).DpiScaleX, Look, reading.Warning, phen, CollapsedSurfaceOpacity);
        string help = reading.Warning is { } warn
            ? $"{reading.Name} · {warn.Summary} · {reading.At.ToLocalTime():g}"
            : $"{reading.Name} · {reading.At.ToLocalTime():g}";
        System.Windows.Automation.AutomationProperties.SetHelpText(badge, help);
        badge.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        badge.Width = Math.Ceiling(badge.DesiredSize.Width);
        badge.Height = badge.DesiredSize.Height;
        return badge;
    }

    private void WeatherPage_Click(object sender, RoutedEventArgs e) => SelectPage(DeckPage.Weather);

    // RenderUsage on the weather page: the shared header and the weather content below it.
    private void RenderWeather()
    {
        RefreshStatus();
        ShowPageContent(DeckPage.Weather);
        ModelToolbar.Visibility = ApplicationPages.Visibility = Visibility.Collapsed;
        ClockLabel.Visibility = Visibility.Visible;
        double width = ContentCanvas.Width, height = ContentCanvas.Height;
        if (!double.IsFinite(width) || !double.IsFinite(height)) return;
        ApplyPageHeader(PanelHeader.ForPanel(height));
        WeatherContent.Margin = new Thickness(_header.ContentSide, 0, _header.ContentSide, 14);
        if (_weatherView is null)
        {
            if (!_expanded && !_preview) return;
            _weatherView = new WeatherView(_app, this);
            _weatherView.IsVisibleChanged += WeatherVisibilityChanged;
            WeatherContent.Children.Add(_weatherView);
        }
        FitWeather();
    }

    internal void FitWeather()
    {
        if (_weatherView is null || !double.IsFinite(ContentCanvas.Width) || !double.IsFinite(ContentCanvas.Height)) return;
        double height = ContentCanvas.Height;
        var margin = WeatherContent.Margin;
        _weatherView.Render(ContentCanvas.Width, height, ContentCanvas.Width - margin.Left - margin.Right, height - _header.Row - margin.Top - margin.Bottom);
    }

    // What the page asks of the panel.
    internal void OpenWeatherSettings(bool addCity = false)
    {
        if (addCity) _app.OpenWeatherAddCity(); else _app.OpenSettingsPage(SettingsWindow.WeatherSettingsPage);
    }

    // Pre-checks whether the weather page is enabled and the clicked warning is still active in saved/loaded weather data,
    // without requiring _weatherView to exist yet (collapsed panel).
    internal bool HasActiveWeatherWarning(string? title)
    {
        if (!DeckPages.Shown(Settings, DeckPage.Weather)) return false;
        WeatherSnapshot? snapshot = _weatherView?.CurrentSnapshot;
        if (snapshot is null && WeatherData.TryReadActiveSnapshot(Settings, out var saved))
            snapshot = saved;
        return WeatherView.FindActiveWarningIndex(snapshot, title, _weatherView?.Clock?.Invoke()) >= 0;
    }

    // Deep-link from a weather warning island notice: decides upfront whether to open the weather page (warning still active)
    // or the notices page (weather page disabled or warning gone), selecting only a single target page.
    internal void OpenWeatherWarningPage(bool byKey, BrimDeck.Core.Notices.Notice notice)
    {
        _app.Notices.Hub.MarkViewed(notice.Id);
        if (!HasActiveWeatherWarning(notice.Title))
        {
            OpenNoticesPage(byKey, notice.Id);
            return;
        }
        if (!_expanded)
        {
            SelectPage(DeckPage.Weather, remember: false);
            _keepPageOnOpen = true;
            try { OpenFromHotkey(byKey: byKey); } finally { _keepPageOnOpen = false; }
        }
        else
        {
            SelectPage(DeckPage.Weather);
        }
        _weatherView?.OpenWarningFor(notice.Title);
    }

    internal void ShowWeatherMenu(Button anchor, ContextMenu menu)
    {
        if (ReferenceEquals(anchor.ContextMenu, _toolbarMenu) && ToolbarMenuOpen) { CloseSourceMenu(); return; }
        ShowToolbarMenu(anchor, menu);
    }
    internal void CloseWeatherMenu() => CloseSourceMenu();
}

// The collapsed weather part: the icon and the temperature (actual or as it feels); the place's last level and the condition when
// switched on. The place is in the secondary color. The icon is centred on the collapsed row's midline (CompactLine), and so is
// each piece of the words (CompactText): the condition by its characters, the temperature by its digits.
internal static class CompactWeatherBadge
{
    internal static FrameworkElement Build(
        string name,
        double temperature,
        double? feels,
        int? code,
        bool day,
        WeatherSettings weather,
        double scale,
        string ink,
        string secondary,
        WeatherInks inks,
        double dpi = 1,
        PanelLook? look = null,
        WeatherLive.WarningDigest? warning = null,
        WeatherPhenomenon? phenomenon = null,
        double? surfaceOpacity = null)
    {
        double height = 16 * scale, gap = 5 * scale;
        var badge = new StackPanel { Orientation = Orientation.Horizontal, Height = height };
        void Add(FrameworkElement child, double before)
        {
            child.VerticalAlignment = VerticalAlignment.Center;
            if (badge.Children.Count > 0) child.Margin = new Thickness(before, 0, 0, 0);
            badge.Children.Add(child);
        }
        if (weather.CompactCity && City.FirstOf(name) is { Length: > 0 } place)
            Add(new CompactWords(place, 12 * scale, secondary) { Height = height }, 0);
        // The dot-matrix page style shows its 7 x 7 dot icon here too.
        double iconSide = 15 * scale;
        var activeLook = look ?? inks.Look;
        var dotPalette = WeatherDotPalette.For(activeLook, surfaceOpacity ?? activeLook.SurfaceOpacity);
        FrameworkElement glyph = weather.Style == WeatherViewStyle.DotMatrix
            ? new WeatherDotGlyph(phenomenon ?? WeatherPhenomenon.Resolve(code, tempC: temperature, feelsLikeC: feels), day, dotPalette) { Width = iconSide, Height = iconSide }
            : new WeatherIcon(WeatherIcons.For(code, day), inks, iconSide);
        if (warning is not null)
        {
            // Keep warning dot inside the fixed 15*scale icon box so compact row width and vertical midline stay exact.
            double dotSize = Math.Max(4.0, 4.5 * scale);
            var dotColor = warning.Tone switch
            {
                WarningTone.Red => activeLook.Hex("danger"),
                WarningTone.Orange => activeLook.Readable(NoticeTones.Warning, PanelThemes.TextContrast),
                WarningTone.Yellow => activeLook.Hex("caution"),
                _ => activeLook.Accent
            };
            var box = new Grid { Width = iconSide, Height = iconSide, IsHitTestVisible = false };
            box.Children.Add(glyph);
            box.Children.Add(new System.Windows.Shapes.Ellipse
            {
                Width = dotSize,
                Height = dotSize,
                Fill = UI.Brush(dotColor),
                Stroke = UI.Brush(activeLook.Hex("surface")),
                StrokeThickness = Math.Max(0.8, 0.9 * scale),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                IsHitTestVisible = false
            });
            glyph = box;
        }
        Add(new CompactMark(glyph) { Height = height }, gap);
        double shown = weather.CompactFeelsLike ? feels ?? temperature : temperature;
        string figure = WeatherText.Degree(shown, weather.Temperature) ?? "";
        string words = weather.CompactCondition && code is { } known ? WeatherText.Condition(known, day) + " " + figure : figure;
        Add(new CompactWords(words, 12.5 * scale, ink, FontWeights.SemiBold) { Height = height }, 4 * scale);
        return badge;
    }
}
