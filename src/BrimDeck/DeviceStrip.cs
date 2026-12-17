using System.Windows;
using System.Windows.Media;
using BrimDeck.Core;

namespace BrimDeck;

// The devices' batteries in the collapsed notch or capsule (CompactPart.Devices), a part of the row of its own: each device a ring
// whose arc is its charge with the device's icon in it, then its figure when the settings show figures (DeckSettings.DeviceFigures).
// The ring takes the device's color for its state (DeviceInks); while charging a bolt sits on it at its lower right; with no reading
// the track alone, the icon faint and a dash. A reading of the last time, shown while the devices are read again, is drawn faded
// (DeviceBattery.Earlier). The icon tells the devices apart, so it stays whatever the state. It draws itself once
// per reading; a device more or fewer builds the row again (Holds), as it changes the part's width. In the column of a notch on a
// side edge (MainWindow.CompactColumn) the devices stand one below the other instead, a line each (Stack).
internal sealed class DeviceStrip : RasterTextElement
{
    // The look of the panel this element is drawn in (PanelLook.Of); the main look outside a panel.
    private PanelLook Look => PanelLook.Of(this);
    private StripDevices _devices;
    private readonly double _scale, _font;
    // The gap between the lines when the devices stand one below the other (Stack); negative while they stand side by side.
    private double _lineGap = -1;

    public DeviceStrip(StripDevices devices, double scale)
    {
        _devices = devices;
        _scale = CompactMusicLayout.SafeScale(scale);
        _font = Math.Max(1, CompactMusicLayout.Half(11.5 * _scale));
        Height = Row;
        IsHitTestVisible = false;
    }

    // A device's line: the collapsed row's height.
    private double Row => Math.Max(1, CompactMusicLayout.Whole(24 * _scale));
    private bool Stacked => _lineGap >= 0;
    // The devices one below the other, a line each with this gap between the lines, for the column on a side edge.
    public void Stack(double gap)
    {
        _lineGap = Math.Max(0, gap);
        int count = _devices.Devices.Count;
        Height = count == 0 ? Row : count * Row + (count - 1) * _lineGap;
    }

    // The ring is as wide as the monitor's dials (MonitorStrip), so the collapsed row's rings read as one size.
    private double Ring => Math.Max(4, CompactMusicLayout.Whole(16 * _scale));
    // Each device keeps the room of the widest figure ("100%"), so the part never moves with the readings.
    private double Slot => Ring + (_devices.Figures ? Math.Round(4 * _scale) + Math.Ceiling(MonitorDraw.Text("100%", _font, Look.Primary, 1).WidthIncludingTrailingWhitespace) : 0);
    private double Gap => Math.Round((_devices.Figures ? 8 : 6) * _scale);
    public double PreferredWidth => _devices.Devices.Count == 0 ? 0 : Stacked ? Slot : _devices.Devices.Count * Slot + (_devices.Devices.Count - 1) * Gap;
    // The narrowest room it may scroll in (CompactScroll): one device's.
    public double LeastWidth => _devices.Devices.Count == 0 ? 0 : Slot;

    // New readings, drawn at once; only for as many devices, with or without figures, as the strip was built for.
    public bool Holds(StripDevices devices) => devices.Devices.Count == _devices.Devices.Count && devices.Figures == _devices.Figures;
    public void SetDevices(StripDevices devices)
    {
        if (_devices.Same(devices)) return;
        _devices = devices;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawing)
    {
        // Each line's midline is the collapsed row's (CompactLine), and its figure is centred on it (CompactText), as the system readings' are.
        double ppd = MonitorDraw.PixelsPerDip(this), row = Row, center = CompactLine.Middle(row, ppd), ring = Ring, stroke = Math.Max(1, 1.5 * _scale), icon = Math.Round(9 * _scale);
        double x = Math.Max(0, Math.Round((ActualWidth - PreferredWidth) / 2));
        foreach (var device in _devices.Devices)
        {
            var middle = new Point(x + ring / 2, center);
            if (device.Earlier) drawing.PushOpacity(DevicesView.EarlierOpacity);
            double badge = Math.Round(7.5 * _scale, MidpointRounding.AwayFromZero);
            bool cut = DevicesView.PushBadgeCut(drawing, device.Charging, middle, (ring - stroke) / 2, badge);
            DevicesView.Ring(drawing, middle, ring, stroke, device.Percent is { } p ? Devices.Clamp(p) / 100.0 : null, device.Ring, look: Look);
            if (device.Percent is null) drawing.PushOpacity(.5);
            DeviceGlyphs.Draw(drawing, device.Kind, new Rect(middle.X - icon / 2, middle.Y - icon / 2, icon, icon), Look.Primary);
            if (device.Percent is null) drawing.Pop();
            if (cut) drawing.Pop();
            if (device.Charging) DevicesView.Badge(drawing, middle, (ring - stroke) / 2, badge, device.Ring, look: Look);
            if (_devices.Figures)
            {
                CompactText.Draw(drawing, this, Devices.Figure(device.Percent), Fonts.Face(UiFontRole.Panel), _font, UI.Brush(device.Percent is null ? Look.Tertiary : device.Figure),
                    x + ring + Math.Round(4 * _scale), center, ppd);
            }
            if (device.Earlier) drawing.Pop();
            // The next line starts on a whole device pixel, so its midline is one as well.
            if (Stacked) center += CompactLine.Snap(row + _lineGap, ppd);
            else x += Slot + Gap;
        }
    }

    // For screen readers: each device, its charge and its state.
    protected override System.Windows.Automation.Peers.AutomationPeer OnCreateAutomationPeer() => new SpokenPeer(this, () => string.Join(Loc.T("；", "; "),
        _devices.Devices.Select(device => device.Name + " " + Devices.Figure(device.Percent) + (device.Earlier ? Loc.T("，上次的读数", ", last reading") : "") + (device.Charging ? Loc.T("，充电中", ", charging")
            : device.Level == MemoryLevel.Critical ? Loc.T("，低电量", ", low") : device.Level == MemoryLevel.Elevated ? Loc.T("，电量偏低", ", getting low") : ""))));
}

// A device as the collapsed row shows it: its name (spoken only), its kind for the icon, its lowest charge, whether it is charging,
// its level, its ring's and figure's colors (DeviceInks), and whether the reading is the last time's.
internal readonly record struct StripDevice(string Name, DeviceKind Kind, int? Percent, bool Charging, MemoryLevel Level, string Ring, string Figure, bool Earlier = false)
{
    public static StripDevice Of(DeviceBattery device, DeviceInks inks)
        => new(device.Name, device.Kind, device.Lowest, device.Charging, inks.Level(device), inks.Ring(device), inks.Figure(device), device.Earlier);
}
// The devices the collapsed row shows, and whether each shows its figure after its ring.
internal sealed record StripDevices(IReadOnlyList<StripDevice> Devices, bool Figures)
{
    public static readonly StripDevices None = new([], true);
    public bool Same(StripDevices other) => Figures == other.Figures && Devices.SequenceEqual(other.Devices);
}
