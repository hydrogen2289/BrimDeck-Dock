namespace BrimDeck.Core;

// What the devices' notices tell (DeviceNotices): a device that connects, a device charging that reaches ChargedPercent, and one
// running on its battery that falls to the warning threshold or to the low one (DeckSettings.DeviceWarningPercent, DeviceLowPercent).
public enum DeviceEventKind { Connected, Charged, Warning, Low }
public sealed record DeviceEvent(DeviceEventKind Kind, DeviceBattery Device);

// Finds the devices' notices in the successive lists the readings give (DeviceBatteries.All). The first full list after the
// readings start (settled) is what was already there and tells nothing. After that a device not in the list before has
// connected, unless it left within Rejoin (a link that dropped and came back). A device charging tells once as its lowest charge
// (DeviceBattery.Lowest) goes from under ChargedPercent to it or over, and one not charging as it goes from over a threshold
// (warning, low) to it or under, the low one alone when one reading crosses both; each tells again only after its charge has been
// back on the other side.
public sealed class DeviceArrivals
{
    public const int ChargedPercent = 80;
    public static readonly TimeSpan Rejoin = TimeSpan.FromSeconds(5);

    private readonly Dictionary<string, int?> _charge = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _left = new(StringComparer.Ordinal);
    private bool _primed;

    // settled: the readings have listed what is connected (DeviceBatteries.Settled). An unsettled list starts over. warning and
    // low: the thresholds of the settings, low under warning.
    public IReadOnlyList<DeviceEvent> Observe(IReadOnlyList<DeviceBattery> devices, bool settled, DateTimeOffset now, int warning, int low)
    {
        if (!settled) { _primed = false; _charge.Clear(); _left.Clear(); return []; }
        var events = new List<DeviceEvent>();
        var present = new HashSet<string>(StringComparer.Ordinal);
        foreach (var device in devices)
        {
            if (device.Earlier || !present.Add(device.Key)) continue;
            int? lowest = device.Lowest;
            if (_charge.TryGetValue(device.Key, out var before))
            {
                bool charging = Charging(device);
                if (charging && lowest >= ChargedPercent && before < ChargedPercent) events.Add(new(DeviceEventKind.Charged, device));
                else if (!charging && lowest <= low && before > low) events.Add(new(DeviceEventKind.Low, device));
                else if (!charging && lowest <= warning && before > warning) events.Add(new(DeviceEventKind.Warning, device));
            }
            else if (_primed && !(_left.TryGetValue(device.Key, out var left) && now - left < Rejoin))
                events.Add(new(DeviceEventKind.Connected, device));
            // A reading that is missing for a moment keeps the one before, so its return does not count as a rise.
            _charge[device.Key] = lowest ?? before;
        }
        foreach (var key in _charge.Keys.Where(key => !present.Contains(key)).ToList()) { _charge.Remove(key); _left[key] = now; }
        foreach (var key in _left.Where(pair => now - pair.Value >= Rejoin).Select(pair => pair.Key).ToList()) _left.Remove(key);
        _primed = true;
        return events;
    }

    // Earbuds charge part by part: any of them (the case aside) charging counts.
    private static bool Charging(DeviceBattery device) => device.Charging || device.Parts.Any(part => part.Part != BatteryPart.Case && part.Charging);
}
