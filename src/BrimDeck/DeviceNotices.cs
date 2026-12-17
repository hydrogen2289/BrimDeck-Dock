using System.Windows;
using System.Windows.Media;
using BrimDeck.Core;
using BrimDeck.Core.Notices;
using BrimDeck.Native;

namespace BrimDeck;

// The devices' plain notices (DeckSettings.DeviceConnectNotice, DeviceBatteryNotice): shown once on the island, not listed. They
// come from the readings the panels already take (DeviceBatteries), so they tell only while the devices are read: while a panel
// shows the devices part or page, or the settings list them. Several at once (devices that reconnect after the computer wakes)
// wait their turn in the island's queue (AttentionCoordinator).
internal sealed class DeviceNotices
{
    private static readonly string AppKey = NoticeKeys.Internal("devices");
    private readonly App _app;
    private readonly DeviceArrivals _arrivals = new();

    public DeviceNotices(App app) => _app = app;

    public void Observe(DeviceBatteries devices)
    {
        var settings = _app.Settings;
        var events = _arrivals.Observe(devices.All, devices.Settled && devices.Demand == DeviceDemand.Watch, DateTimeOffset.UtcNow,
            settings.DeviceWarningPercent, settings.DeviceLowPercent);
        if (events.Count == 0 || _app.Notices is null || !settings.NoticesEnabled) return;
        foreach (var change in events)
        {
            bool wanted = change.Kind == DeviceEventKind.Connected ? settings.DeviceConnectNotice : settings.DeviceBatteryNotice;
            // A device the user hid from both the collapsed row and the page tells nothing; one they named shows that name.
            var choice = DeviceLists.Find(settings.DeviceChoices, change.Device.Key);
            if (!wanted || choice is { Collapsed: false, Expanded: false }) continue;
            var device = change.Device;
            string name = choice?.Label is { Length: > 0 } label ? label : device.Name;
            string body = change.Kind switch
            {
                DeviceEventKind.Connected => Loc.T("已连接", "Connected") + (device.Lowest is { } percent ? " · " + Devices.Figure(percent) : ""),
                DeviceEventKind.Charged => Loc.T("已充到 ", "Charged to ") + Devices.Figure(device.Lowest),
                _ => Loc.T("电量降到 ", "Down to ") + Devices.Figure(device.Lowest)
            };
            var now = DateTimeOffset.Now;
            _app.Notices.Post(new NoticeInput
            {
                Origin = NoticeOrigin.Internal, AppKey = AppKey, AppName = Loc.T("设备", "Devices"),
                InstanceKey = $"devices:{change.Kind}:{device.Key}:{now.ToUnixTimeMilliseconds()}",
                IconRef = DeviceIcon.Ref(device),
                Title = name, Body = body, Category = NoticeCategory.Info, Level = NoticeLevel.Plain, CreatedAt = now, Unlisted = true
            });
        }
    }
}

// A device notice's icon: the device's reading as it was when the notice was sent, "device:<kind>:<percent>:<charging>:<key>" (the
// percent "-" with none; the key last, as it may hold colons). The key finds the device's own colors (DeviceInks).
internal static class DeviceIcon
{
    private const string Prefix = "device:";
    public static string Ref(DeviceBattery device)
        => Prefix + device.Kind + ":" + (device.Lowest is { } percent ? percent.ToString(System.Globalization.CultureInfo.InvariantCulture) : "-") + ":"
            + (device.Charging ? "1" : "0") + ":" + device.Key;
    public static DeviceBattery? Read(string? iconRef)
    {
        if (iconRef is null || !iconRef.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        var parts = iconRef[Prefix.Length..].Split(':', 4);
        if (parts.Length < 4) return null;
        var kind = Enum.TryParse(parts[0], out DeviceKind read) ? read : DeviceKind.Other;
        int? percent = int.TryParse(parts[1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var p) ? p : null;
        return new DeviceBattery(parts[3], "", kind, DeviceSource.Hid, percent) { Charging = parts[2] == "1" };
    }
}

// A device notice's mark, drawn as the collapsed row draws a device (DeviceStrip) and as large as a notice's icon: the ring whose arc
// is the charge, in the device's color for its state (DeviceInks), the device's icon in its middle, faint with no reading, and the
// bolt at its lower right while charging. Every part is placed from the element's own middle.
internal sealed class DeviceNoticeMark : FrameworkElement
{
    private readonly DeviceBattery _device;
    private readonly double _scale;
    private readonly string _ring;
    private readonly PanelLook _look;

    public DeviceNoticeMark(DeviceBattery device, double size, double scale, DeviceInks inks, PanelLook look)
    {
        _device = device; _scale = scale; _look = look; _ring = inks.Ring(device);
        Width = size; Height = size;
        IsHitTestVisible = false;
    }

    protected override void OnRender(DrawingContext drawing)
    {
        // The collapsed row's proportions: a ring of 16 with a stroke of 1.5, an icon of 9 and a bolt of 7.5, taken to this size.
        double ring = Width, grow = ring / (16 * _scale), stroke = Math.Max(1, 1.5 * _scale * grow), icon = Math.Round(9 * _scale * grow);
        var middle = new Point(ring / 2, ring / 2);
        int? percent = _device.Percent;
        double badge = Math.Round(7.5 * _scale * grow, MidpointRounding.AwayFromZero);
        bool cut = DevicesView.PushBadgeCut(drawing, _device.Charging, middle, (ring - stroke) / 2, badge);
        DevicesView.Ring(drawing, middle, ring, stroke, percent is { } p ? Devices.Clamp(p) / 100.0 : null, _ring, look: _look);
        if (percent is null) drawing.PushOpacity(.5);
        DeviceGlyphs.Draw(drawing, _device.Kind, new Rect(middle.X - icon / 2, middle.Y - icon / 2, icon, icon), _look.Primary);
        if (percent is null) drawing.Pop();
        if (cut) drawing.Pop();
        if (_device.Charging)
            DevicesView.Badge(drawing, middle, (ring - stroke) / 2, badge, _ring, look: _look);
    }
}
