using System.Text.Json;

namespace BrimDeck.Core;

// Time left and time to full for a wireless device, worked out from how its percent moved while BrimDeck was reading it
// (DeviceBatteryPace). Null where there is not yet enough to go on, or the reading is too coarse to trust.
public readonly record struct DeviceBatteryEstimate(TimeSpan? TimeLeft, TimeSpan? TimeToFull);

// Remembers recent charge readings per device while the setting is on, and turns them into an estimate. Fed from the devices'
// existing reports only: it never asks a device for anything further. Kept across runs in device-battery-pace.json
// (DeviceBatteryPaceStore), one file for every profile; turning the setting off keeps it, and only Clear in the settings erases it.
//
// Each device learns a rate per mode (discharging, charging) in percent per hour of use. Every time the percent goes past the
// furthest it had reached (lower while discharging, higher while charging) and BrimDeck saw the device from that earlier change
// to this one (no gap longer than MaxAway in between), the hours that took per percent move the learned hours per percent toward
// it by RateWeight. A reading that goes back by a percent and returns is a meter wavering and teaches nothing. An interval with a
// gap (BrimDeck closed, devices not read, the device gone, the PC asleep) does not teach anything either, as it is unknown whether
// the device was used then. The estimate is the charge left (or to fill) divided by
// the learned rate, so it is hours of use. Until a device has learned a rate in its present mode, the estimate falls back to the
// slope of its recent readings over elapsed time. Call Observe on a steady tick while estimates are on so a gap can be told apart
// from a stable percent.
public sealed class DeviceBatteryPace
{
    public const int MaxSamples = 48;
    public static readonly TimeSpan KeepFor = TimeSpan.FromDays(7);
    // A discharge that has barely moved is noise on a mouse that reports in whole percents; charging usually moves faster.
    public static readonly TimeSpan MinDischargeSpan = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan MinChargeSpan = TimeSpan.FromMinutes(2);
    // Keyboards and some mice last for weeks on a charge.
    public static readonly TimeSpan Longest = TimeSpan.FromDays(60);
    // How often the app should call Observe while estimates are on, so a device in view is never mistaken for a gap.
    public static readonly TimeSpan TickEvery = TimeSpan.FromSeconds(30);
    // Longer than this since the device was last seen: BrimDeck was away or the device left the list; the interval has a gap.
    public static readonly TimeSpan MaxAway = TimeSpan.FromMinutes(2);
    // Weight of the newest seen interval in the learned hours per percent. A quarter follows a real change in use within a few
    // percent while one odd interval moves the estimate by a quarter of its difference at most. The hours are averaged, not the
    // rate, so an interval cut short (a percent read late, then the next one early) cannot multiply the rate.
    public const double RateWeight = 0.25;
    // Two percent changes closer than this are a meter settling, not use; that interval does not teach the rate.
    public static readonly TimeSpan MinInterval = TimeSpan.FromMinutes(1);
    // A 1 % bump from a reconnect or a coarse meter is noise; more than that starts a new slope, and a new interval to learn from.
    public const int ReverseSlackPercent = 1;
    // Slower than this (percent per hour) gives no estimate: a charger that barely moves it, or a device that is not being used.
    private const double SlowestCharge = 0.5, SlowestDischarge = 0.05;

    private sealed class SampleRow
    {
        public DateTimeOffset At { get; set; }
        public int Percent { get; set; }
        public bool Charging { get; set; }
    }
    private sealed class DeviceRow
    {
        public string Key { get; set; } = "";
        // Learned rates in percent per hour of use; null until one was learned, and in files written before they were kept.
        public double? DischargeRate { get; set; }
        public double? ChargeRate { get; set; }
        public List<SampleRow> Samples { get; set; } = [];
    }

    private readonly record struct Sample(DateTimeOffset At, int Percent, bool Charging);
    private readonly record struct Rates(double? Discharge, double? Charge)
    {
        public double? In(bool charging) => charging ? Charge : Discharge;
        public bool Any => Discharge is not null || Charge is not null;
    }
    // The furthest percent the device has reached in its present mode while in view, and when BrimDeck saw it get there. At is
    // null for the percent it had when it came into view, the mode changed or a bump reset it: where within that percent the
    // charge stood is unknown, so the interval up to the next change cannot be timed.
    private readonly record struct Edge(DateTimeOffset? At, int Percent, bool Charging);

    private readonly Dictionary<string, List<Sample>> _series = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Rates> _rates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _lastSeen = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Edge> _edges = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    // Set when the kept samples or rates changed; cleared by Serialize.
    public bool Dirty { get; private set; }

    // Drops every kept reading and learned rate (Clear readings in the settings); DeviceBatteryPaceStore.Erase removes the file.
    public void Clear()
    {
        lock (_gate)
        {
            _series.Clear();
            _rates.Clear();
            _lastSeen.Clear();
            _edges.Clear();
            Dirty = false;
        }
    }

    // Estimates were turned off, or nothing is being read: whatever happens until the next Observe is a gap.
    public void Pause()
    {
        lock (_gate)
        {
            _lastSeen.Clear();
            _edges.Clear();
        }
    }

    // Replaces what is kept with a file's contents (Start), trimmed to what is still worth keeping.
    public void Load(string? json, DateTimeOffset now)
    {
        lock (_gate)
        {
            _series.Clear();
            _rates.Clear();
            _lastSeen.Clear();
            _edges.Clear();
            foreach (var (key, (list, rates)) in Parse(json, now))
            {
                if (list.Count > 0) _series[key] = list;
                if (rates.Any) _rates[key] = rates;
            }
            Dirty = false;
        }
    }

    // Records a sample when a device's percent or charging state changed, and learns from an interval seen from end to end.
    // Earlier / asleep / stepped readings are skipped. Call on each roster change and on TickEvery while estimates are on.
    public void Observe(IReadOnlyList<DeviceBattery> devices, DateTimeOffset now)
    {
        lock (_gate)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var device in devices)
            {
                if (!Eligible(device)) continue;
                string key = device.Key;
                seen.Add(key);
                int percent = Devices.Clamp(device.Lowest!.Value);
                bool charging = device.Charging;
                if (!_series.TryGetValue(key, out var list)) _series[key] = list = [];
                if (Trim(list, now)) Dirty = true;

                bool inView = _lastSeen.TryGetValue(key, out var lastSeen) && now >= lastSeen && now - lastSeen <= MaxAway;
                _lastSeen[key] = now;
                if (!inView || !_edges.TryGetValue(key, out var edge) || edge.Charging != charging)
                    _edges[key] = new Edge(null, percent, charging);
                else
                {
                    int ahead = charging ? percent - edge.Percent : edge.Percent - percent;
                    // Past the furthest percent so far: the interval since BrimDeck saw it reach that percent is timed at both ends.
                    if (ahead > 0)
                    {
                        if (edge.At is { } from) Learn(key, now - from, ahead, charging);
                        _edges[key] = new Edge(now, percent, charging);
                    }
                    // Back by more than a wavering meter: a recharge the device does not report, or a reconnect; start over.
                    else if (-ahead > ReverseSlackPercent) _edges[key] = new Edge(null, percent, charging);
                }

                if (list.Count > 0)
                {
                    var last = list[^1];
                    if (last.Percent == percent && last.Charging == charging) continue;
                }
                list.Add(new Sample(now, percent, charging));
                if (list.Count > MaxSamples) list.RemoveRange(0, list.Count - MaxSamples);
                Dirty = true;
            }
            foreach (var key in _lastSeen.Keys.Where(key => !seen.Contains(key)).ToList())
            {
                _lastSeen.Remove(key);
                _edges.Remove(key);
            }
            foreach (var key in _series.Keys.Where(key => !seen.Contains(key)).ToList())
            {
                if (Trim(_series[key], now)) Dirty = true;
                if (_series[key].Count == 0) { _series.Remove(key); Dirty = true; }
            }
        }
    }

    // Moves the learned hours per percent toward this interval's, and keeps the result as a rate. An interval too quick to be use
    // teaches nothing.
    private void Learn(string key, TimeSpan span, int moved, bool charging)
    {
        if (moved <= 0 || span < MinInterval) return;
        double perPercent = span.TotalHours / moved;
        var rates = _rates.TryGetValue(key, out var kept) ? kept : default;
        double learned = rates.In(charging) is { } old ? 1 / old + RateWeight * (perPercent - 1 / old) : perPercent;
        double next = 1 / learned;
        _rates[key] = charging ? rates with { Charge = next } : rates with { Discharge = next };
        Dirty = true;
    }

    public DeviceBatteryEstimate Of(DeviceBattery device, DateTimeOffset now) => Estimate(device, now).Estimate;

    // The learned rate in the present mode when there is one. Otherwise the elapsed-time slope of the latest readings in this mode,
    // or, while that slope is still too short, the last earlier slope that gave an estimate. Collecting only while the device has
    // nothing to go on at all (a new device, or after Clear). A full battery, an empty one, or a rate too slow gives no estimate and
    // is not collecting.
    private (DeviceBatteryEstimate Estimate, bool Collecting) Estimate(DeviceBattery device, DateTimeOffset now)
    {
        if (!Eligible(device)) return (default, false);
        bool charging = device.Charging;
        int percent = Devices.Clamp(device.Lowest!.Value);
        if (charging ? percent >= 100 : percent <= 0) return (default, false);
        lock (_gate)
        {
            bool learned = _rates.TryGetValue(device.Key, out var rates) && rates.Any;
            if (rates.In(charging) is { } rate) return (FromRate(rate, charging, percent), false);
            if (!_series.TryGetValue(device.Key, out var list)) return (default, !learned);
            Trim(list, now);
            if (list.Count == 0) return (default, !learned);
            var mode = new List<Sample>();
            for (int i = list.Count - 1; i >= 0; i--)
            {
                if (list[i].Charging != charging) break;
                mode.Add(list[i]);
            }
            mode.Reverse();
            var points = Session(mode, charging);
            var kind = TrySlope(points, charging, percent, out var estimate);
            if (kind == SlopeKind.Ready) return (estimate, false);
            if (kind == SlopeKind.Unusable) return (default, false);
            if (Holdover(mode, points.Count, charging, percent) is { } held) return (held, false);
            return (default, !learned && !HasUsableHistory(list));
        }
    }

    private static DeviceBatteryEstimate FromRate(double rate, bool charging, int percent)
    {
        if (charging) return rate < SlowestCharge ? default : new(null, Bounded(TimeSpan.FromHours((100 - percent) / rate)));
        return rate < SlowestDischarge ? default : new(Bounded(TimeSpan.FromHours(percent / rate)), null);
    }

    // The detail line's estimate, or that readings are still being collected on a new device; null when there is nothing to say
    // (the device cannot be estimated, or the readings give no estimate).
    public string? Status(DeviceBattery device, DateTimeOffset now)
    {
        var (estimate, collecting) = Estimate(device, now);
        if (estimate.TimeToFull is { } full)
            return Loc.T("约 " + PowerFormat.UseHours(full) + " 充满", "~" + PowerFormat.UseHours(full) + " to full");
        if (estimate.TimeLeft is { } left)
            return Loc.T("约 " + PowerFormat.UseHours(left) + " 可用", "~" + PowerFormat.UseHours(left) + " left");
        return collecting ? Loc.T("正在收集电量数据…", "Collecting battery data…") : null;
    }

    public string Serialize()
    {
        lock (_gate)
        {
            Dirty = false;
            var rows = _series.Keys.Union(_rates.Keys).Distinct(StringComparer.Ordinal).OrderBy(key => key, StringComparer.Ordinal)
                .Select(key =>
                {
                    var rates = _rates.TryGetValue(key, out var kept) ? kept : default;
                    var samples = _series.TryGetValue(key, out var list) ? list : [];
                    return new DeviceRow
                    {
                        Key = key,
                        DischargeRate = rates.Discharge,
                        ChargeRate = rates.Charge,
                        Samples = [.. samples.Select(sample => new SampleRow { At = sample.At, Percent = sample.Percent, Charging = sample.Charging })]
                    };
                }).ToList();
            return JsonSerializer.Serialize(rows, Options);
        }
    }

    public static DeviceBatteryPace FromFile(string? json, DateTimeOffset now)
    {
        var pace = new DeviceBatteryPace();
        pace.Load(json, now);
        return pace;
    }

    private static Dictionary<string, (List<Sample> Samples, Rates Rates)> Parse(string? json, DateTimeOffset now)
    {
        var series = new Dictionary<string, (List<Sample>, Rates)>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(json)) return series;
        try
        {
            var rows = JsonSerializer.Deserialize<List<DeviceRow>>(json, Options) ?? [];
            foreach (var row in rows.Where(row => row is { Key.Length: > 0 }).Take(256))
            {
                var list = new List<Sample>();
                // A file edited by hand or cut short can hold null samples; they are skipped, never thrown on at start.
                foreach (var sample in (row.Samples ?? []).Where(sample => sample is { Percent: >= 0 and <= 100 }).Take(MaxSamples))
                    list.Add(new Sample(sample.At, sample.Percent, sample.Charging));
                list.Sort((a, b) => a.At.CompareTo(b.At));
                Trim(list, now);
                if (list.Count > MaxSamples) list.RemoveRange(0, list.Count - MaxSamples);
                var rates = new Rates(Valid(row.DischargeRate), Valid(row.ChargeRate));
                if (list.Count > 0 || rates.Any) series[row.Key] = (list, rates);
            }
        }
        catch (JsonException) { }
        return series;
    }

    private static double? Valid(double? rate) => rate is { } value && double.IsFinite(value) && value > 0 ? value : null;

    private enum SlopeKind { Incomplete, Ready, Unusable }

    // Turns a session into an elapsed-time estimate at the given percent. Incomplete: still too few or too short. Unusable: a
    // slope that finished but is too slow, or out of range.
    private static SlopeKind TrySlope(List<Sample> points, bool charging, int percent, out DeviceBatteryEstimate estimate)
    {
        estimate = default;
        if (points.Count < 2) return SlopeKind.Incomplete;
        var last = points[^1];
        int first = -1;
        for (int i = 0; i < points.Count; i++)
        {
            if (points[i].Percent != last.Percent) { first = i; break; }
        }
        if (first < 0) return SlopeKind.Incomplete;
        var span = last.At - points[first].At;
        if (span < (charging ? MinChargeSpan : MinDischargeSpan)) return SlopeKind.Incomplete;
        int moved = charging ? last.Percent - points[first].Percent : points[first].Percent - last.Percent;
        if (moved <= 0) return SlopeKind.Incomplete;
        double rate = moved / span.TotalHours;
        var result = FromRate(rate, charging, percent);
        if (result.TimeLeft is null && result.TimeToFull is null) return SlopeKind.Unusable;
        estimate = result;
        return SlopeKind.Ready;
    }

    // The latest earlier session in this mode that still gives an estimate at the current percent.
    private static DeviceBatteryEstimate? Holdover(List<Sample> mode, int currentCount, bool charging, int percent)
    {
        int keep = mode.Count - currentCount;
        while (keep > 0)
        {
            var rest = mode.GetRange(0, keep);
            var session = Session(rest, charging);
            if (session.Count == 0) break;
            if (TrySlope(session, charging, percent, out var estimate) == SlopeKind.Ready) return estimate;
            if (session.Count >= keep) break;
            keep -= session.Count;
        }
        return null;
    }

    // True when any finished session, in either mode, already produced an estimate. Used so a known device does not go back
    // to collecting after a reconnect or a mode change.
    private static bool HasUsableHistory(List<Sample> list)
    {
        foreach (var charging in new[] { false, true })
        {
            var mode = new List<Sample>();
            foreach (var sample in list)
            {
                if (sample.Charging == charging) mode.Add(sample);
            }
            int keep = mode.Count;
            while (keep > 0)
            {
                var rest = mode.GetRange(0, keep);
                var session = Session(rest, charging);
                if (session.Count == 0) break;
                if (TrySlope(session, charging, session[^1].Percent, out _) == SlopeKind.Ready) return true;
                if (session.Count >= keep) break;
                keep -= session.Count;
            }
        }
        return false;
    }

    // The newest suffix that still moves with the mode. A reverse bump starts a new slope.
    private static List<Sample> Session(List<Sample> mode, bool charging)
    {
        int start = mode.Count - 1;
        for (int i = mode.Count - 2; i >= 0; i--)
        {
            int delta = mode[i + 1].Percent - mode[i].Percent;
            if (charging ? delta < -ReverseSlackPercent : delta > ReverseSlackPercent) break;
            start = i;
        }
        return start < 0 ? [] : mode.GetRange(start, mode.Count - start);
    }

    private static bool Eligible(DeviceBattery device)
        => device.Lowest is not null && !device.Earlier && !device.Asleep && device.Accuracy != BatteryAccuracy.Steps;

    private static bool Trim(List<Sample> list, DateTimeOffset now)
    {
        var keep = now - KeepFor;
        int drop = 0;
        while (drop < list.Count && list[drop].At < keep) drop++;
        if (drop == 0) return false;
        list.RemoveRange(0, drop);
        return true;
    }

    private static TimeSpan? Bounded(TimeSpan time) => time > TimeSpan.Zero && time <= Longest ? time : null;

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };
}
