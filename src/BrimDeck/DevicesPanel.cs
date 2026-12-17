using System.Windows;
using BrimDeck.Core;
using BrimDeck.Native;

namespace BrimDeck;

// The devices page and the collapsed devices' reading. The sources (App.Devices) run while any panel shows either; every panel
// draws the same readings. As the monitor page, the page is built once per layout step (DevicesLayout), theme and language,
// stretches within a step and crossfades into a new build of itself (MonitorCrossfade); readings only change what it draws.
public partial class MainWindow
{
    private DevicesView? _devicesView;
    private string _devicesKey = "";
    private DevicesLayout? _devicesLayout;
    private bool _devicesShowing, _deviceStripShowing;

    private void InitializeDevices()
    {
        _app.DevicesChanged += DevicesChanged;
        Closed += (_, _) => { _app.DevicesChanged -= DevicesChanged; _app.PresentDevices(this, false, false); };
    }

    // The devices the page shows, in the settings' order and under their names (DeviceLists.Expanded). Made once per roster and
    // per settings (each change of either is a new object), as it is asked several times for each change.
    internal IReadOnlyList<DeviceBattery> ShownDevices
    {
        get
        {
            var all = _app.Devices?.Showing ?? [];
            var choices = Settings.DeviceChoices;
            if (!ReferenceEquals(all, _shownFrom.All) || !ReferenceEquals(choices, _shownFrom.Choices))
            {
                _shown = DeviceLists.Expanded(all, choices);
                _shownFrom = (all, choices);
            }
            return _shown;
        }
    }
    private IReadOnlyList<DeviceBattery> _shown = [];
    private (IReadOnlyList<DeviceBattery>? All, List<DeviceChoice>? Choices) _shownFrom;
    private bool DevicesSettled => _app.Devices?.Settled == true;

    // Each device's colors and levels as the settings give them, cached until colors, choices, thresholds or look change.
    private DeviceInks? _inks;
    private (MonitorColors? Colors, List<DeviceChoice>? Choices, int Warning, int Low, PanelLook? Look, int LookGen, bool HighContrast) _inksFrom;
    private DeviceInks Inks
    {
        get
        {
            var colors = MonitorThemeColors.For(Settings, Look);
            var choices = Settings.DeviceChoices;
            int warning = Settings.DeviceWarningPercent, low = Settings.DeviceLowPercent, gen = Look.Generation;
            bool hc = SystemParameters.HighContrast;
            if (_inks is null || !ReferenceEquals(colors, _inksFrom.Colors) || !ReferenceEquals(choices, _inksFrom.Choices)
                || warning != _inksFrom.Warning || low != _inksFrom.Low || !ReferenceEquals(Look, _inksFrom.Look)
                || gen != _inksFrom.LookGen || hc != _inksFrom.HighContrast)
            {
                _inks = new(colors, choices, warning, low, Look);
                _inksFrom = (colors, choices, warning, low, Look, gen, hc);
            }
            return _inks;
        }
    }

    // Asked with the monitor's demand (UpdateMonitorDemand): whenever the panel opens, closes, changes page or is hidden, and
    // whenever the collapsed row is built.
    private void UpdateDevicesDemand()
    {
        bool seen = IsVisible && !IsSuppressed && !DisplayPower.Off;
        bool page = _expanded && CurrentPage == DeckPage.Devices && seen;
        // The collapsed part is read for while it is chosen, before it shows: it joins the row only once a device reports.
        bool strip = !_expanded && Settings.ShowsDevices(EffectiveStyle) && seen;
        // The line that opens into the capsule or the notch keeps that style's devices read, as it would (MonitorPanel.UpdateMonitorDemand).
        bool ahead = !_expanded && LineIsland is { } island && Settings.ShowsDevices(island) && EffectiveStyle == CompactStyle.Line && seen;
        _app.PresentDevices(this, page, strip || ahead);
        // Opened again, the page shows the readings as they are now, not as it left them. Devices that came or went while it was
        // closed (DevicesChanged skips the page then) can need another layout step: one device's layout puts every device in the
        // same place, so a second one found while the panel was closed was drawn over the first. The page is built again for the
        // new step, at once, with no crossfade from the old.
        if (page && !_devicesShowing && _devicesView is not null)
        {
            if (DevicesKey() != _devicesKey) RenderDevices(handover: false);
            else _devicesView.Update(ShownDevices, DevicesSettled, motion: false);
            _app.Devices?.Refresh();
        }
        bool wasStrip = _deviceStripShowing;
        _devicesShowing = page;
        _deviceStripShowing = strip;
        if (strip && !wasStrip && !_inRenderCompact) UpdateCompactDevices();
    }

    private void UpdateCompactDevices()
    {
        // The part joins with the first charge reported and leaves with the last; a device more or fewer changes its width: the
        // row is built again for either. Otherwise the part takes the new readings in place.
        var devices = StripDevices();
        bool shows = devices.Devices.Any(device => device.Percent is not null);
        if (_compactDevices is { } strip && shows && strip.Holds(devices)) strip.SetDevices(devices);
        else if (shows || _compactDevices is not null) RenderCompact();
    }

    private void DevicesChanged()
    {
        if (!_expanded)
        {
            if (!Settings.ShowsDevices(EffectiveStyle)) return;
            UpdateCompactDevices();
            return;
        }
        if (CurrentPage != DeckPage.Devices || _devicesView is null) return;
        if (DevicesKey() != _devicesKey) { RenderDevices(); return; }
        _devicesView.Update(ShownDevices, DevicesSettled, Animates);
    }

    // The devices the collapsed row shows (DeviceLists.Collapsed), with their colors.
    private StripDevices CurrentStripDevices()
    {
        var inks = Inks;
        return new([.. DeviceLists.Collapsed(_app.Devices?.Showing ?? [], Settings.DeviceChoices).Select(device => StripDevice.Of(device, inks))], Settings.DeviceFigures);
    }
    // What the collapsed row shows: the devices as they are, kept while they are being listed again (the display came back on, a
    // suppression ended), so the part does not drop out for the moment the sources take to report.
    private StripDevices StripDevices()
    {
        var devices = CurrentStripDevices();
        if (devices.Devices.Any(device => device.Percent is not null) || DevicesSettled || _stripDevices.Figures != devices.Figures) _stripDevices = devices;
        return _stripDevices;
    }
    private StripDevices _stripDevices = BrimDeck.StripDevices.None;
    // The collapsed part as the row is built: none while the surface does not show it or no device reports a charge.
    private DeviceStrip? _compactDevices;
    private DeviceStrip? CompactDevices(double scale)
    {
        _compactDevices = null;
        if (!Settings.ShowsDevices(EffectiveStyle)) return null;
        var devices = StripDevices();
        return devices.Devices.Any(device => device.Percent is not null) ? _compactDevices = new DeviceStrip(devices, scale) : null;
    }

    private DevicesLayout CurrentDevicesLayout()
    {
        double height = ContentCanvas.Height;
        return DevicesLayout.For(ContentCanvas.Width - 2 * _header.ContentSide, height - _header.Row - MonitorBottom(height), ShownDevices.Count, _devicesView is not null ? _devicesLayout : null);
    }
    private string DevicesKey() => string.Join("|", CurrentDevicesLayout(), Settings.MonitorPalette, Settings.MonitorPalette == MonitorPalette.Custom ? Settings.MonitorCustomColors.Key : "",
        Inks.Key, Loc.Language, Look.Generation, SystemParameters.HighContrast, Settings.DeviceBatteryEstimates);

    // A size change within a layout step stretches these controls. Device changes update the values independently.
    private void FitDevicesDuringResize()
    {
        double height = ContentCanvas.Height;
        if (_devicesView is not null && DevicesContent.IsVisible && DevicesContent.Children.Contains(_devicesView)
            && _header == PanelHeader.ForPanel(height).WithControlsOf(SharedHeader()) && _devicesLayout == CurrentDevicesLayout())
        {
            DevicesContent.Margin = new Thickness(_header.ContentSide, 0, _header.ContentSide, MonitorBottom(height));
            return;
        }
        RenderDevices();
    }

    // handover: a page on screen crossfades into the new build; false replaces it at once.
    private void RenderDevices(bool handover = true)
    {
        bool shown = handover && DevicesContent.Visibility == Visibility.Visible && _devicesView is not null && DevicesContent.Children.Contains(_devicesView);
        RefreshStatus();
        ShowPageContent(DeckPage.Devices);
        ModelToolbar.Visibility = Visibility.Collapsed; ApplicationPages.Visibility = Visibility.Collapsed; ClockLabel.Visibility = Visibility.Visible;
        double width = ContentCanvas.Width, height = ContentCanvas.Height;
        if (!double.IsFinite(width) || !double.IsFinite(height)) return;
        ApplyPageHeader(PanelHeader.ForPanel(height));
        DevicesContent.Margin = new Thickness(_header.ContentSide, 0, _header.ContentSide, MonitorBottom(height));
        var key = DevicesKey();
        // The same step: the page stays, and only shows the devices as they are now (a device switched off in the settings).
        if (_devicesView is not null && key == _devicesKey && DevicesContent.Children.Contains(_devicesView)) { _devicesView.Update(ShownDevices, DevicesSettled, Animates); return; }
        var layout = CurrentDevicesLayout();
        _devicesKey = key; _devicesLayout = layout;
        var old = shown ? _devicesView : null;
        _devicesView = new DevicesView(layout, Inks, Settings.DeviceBatteryEstimates ? _app.DevicePace : null);
        _devicesView.Update(ShownDevices, DevicesSettled, motion: false);
        if (old is not null) MonitorCrossfade.Swap(DevicesContent, _devicesView, old, MonitorMotion);
        else { DevicesContent.Children.Clear(); DevicesContent.Children.Add(_devicesView); }
    }
}
