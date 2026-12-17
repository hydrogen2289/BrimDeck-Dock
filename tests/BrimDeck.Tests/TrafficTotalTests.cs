using System.Text.Json;
using BrimDeck.Core;

// Traffic totals over a period: timezone/DST boundaries, setting migration, formatting, compact readings, presets, and speech.
static class TrafficTotalTests
{
    private const CompactMonitorItems Down = CompactMonitorItems.DownloadTotal, Up = CompactMonitorItems.UploadTotal, Cpu = CompactMonitorItems.Cpu;

    public static void Run(Action<string, bool> check)
    {
        Periods(check);
        Setting(check);
        Format(check);
        Readings(check);
        Saved(check);
        Speech(check);
    }

    private static void Periods(Action<string, bool> check)
    {
        var china = TimeZoneInfo.CreateCustomTimeZone("UTC+8", TimeSpan.FromHours(8), "UTC+8", "UTC+8");
        var now = new DateTimeOffset(2026, 11, 15, 19, 0, 0, TimeSpan.FromHours(8));
        var midnight = new DateTimeOffset(2026, 11, 15, 0, 0, 0, TimeSpan.FromHours(8));
        var pacific = TimeZoneInfo.FindSystemTimeZoneById("Pacific Standard Time");
        check("Traffic period: 1/7/30-day rolling windows, local midnight across UTC day boundary, and DST spring-forward offset",
            TrafficPeriods.Start(TrafficPeriod.Day, now, china) == now.AddDays(-1)
            && TrafficPeriods.Start(TrafficPeriod.Week, now, china) == now.AddDays(-7)
            && TrafficPeriods.Start(TrafficPeriod.Month, now, china) == now.AddDays(-30)
            && TrafficPeriods.Start(TrafficPeriod.Today, now, china) == midnight
            && TrafficPeriods.Start(TrafficPeriod.Today, now.ToUniversalTime(), china) == midnight
            && TrafficPeriods.Start(TrafficPeriod.Today, new DateTimeOffset(2026, 11, 14, 16, 30, 0, TimeSpan.Zero), china) == midnight
            && TrafficPeriods.Start(TrafficPeriod.Today, new DateTimeOffset(2026, 3, 8, 12, 0, 0, TimeSpan.FromHours(-7)), pacific) == new DateTimeOffset(2026, 3, 8, 0, 0, 0, TimeSpan.FromHours(-8)));
    }

    private static void Setting(Action<string, bool> check)
    {
        var settings = SettingsMigrations.Read("""{"AppVersion":"1.3.1"}""");
        bool defaultsToday = new DeckSettings().MonitorTrafficPeriod == TrafficPeriod.Today && settings.MonitorTrafficPeriod == TrafficPeriod.Today;
        settings.MonitorTrafficPeriod = TrafficPeriod.Week;
        check("Traffic setting: defaults to Today, round-trips, rejects invalid values, and is shared across profiles",
            defaultsToday && SettingsMigrations.Read(JsonSerializer.Serialize(settings)).MonitorTrafficPeriod == TrafficPeriod.Week
            && SettingsMigrations.Read("""{"AppVersion":"1.3.1","MonitorTrafficPeriod":9}""").MonitorTrafficPeriod == TrafficPeriod.Today
            && !Profiles.IsProfileKey(nameof(DeckSettings.MonitorTrafficPeriod)));
    }

    private static void Format(Action<string, bool> check)
    {
        string T(double bytes) => MonitorFormat.Total(bytes).Text;
        check("Total format: scales B..TB, promotes at rounding boundary without showing 1000, and clamps bad values to 0 B",
            T(0) == "0 B" && T(512) == "512 B" && T(1_500) == "1.50 KB" && T(21_000_000) == "21.0 MB" && T(202_000_000) == "202 MB"
            && T(1_240_000_000) == "1.24 GB" && T(2_500_000_000_000) == "2.50 TB"
            && T(999) == "999 B" && T(999.6) == "1.00 KB" && T(999_400) == "999 KB" && T(999_600) == "1.00 MB" && T(999_600_000) == "1.00 GB"
            && T(-5) == "0 B" && T(double.NaN) == "0 B" && T(double.PositiveInfinity) == "0 B");
        check("Total format: compact format uses one-letter units",
            MonitorFormat.CompactTotal(21_000_000) is { Number: "21.0", Unit: "M" }
            && MonitorFormat.CompactTotal(202_000_000) is { Number: "202", Unit: "M" }
            && MonitorFormat.CompactTotal(0) is { Number: "0", Unit: "B" }
            && MonitorFormat.CompactTotal(3_000_000_000) is { Number: "3.00", Unit: "G" });
    }

    private static MonitorSnapshot Snapshot(NetworkSample? network) => MonitorSnapshot.Empty(4, "test") with
    {
        Network = network is { } sample ? Reading<NetworkSample>.Of(sample) : Reading<NetworkSample>.Unavailable("waiting")
    };

    private static void Readings(Action<string, bool> check)
    {
        var order = CompactMonitor.Order.ToList();
        var leave = CompactMonitor.LeaveOrder.ToList();
        var widths = CompactMonitor.Widths(CompactMonitorItems.None, 16, _ => 0, 16, 30, 40, traffic: 50);
        check("Traffic readings: table/leave order, roles, no figure toggle, and distinct traffic width",
            order.IndexOf(Down) == order.IndexOf(CompactMonitorItems.Download) + 1 && order.IndexOf(Up) == order.IndexOf(CompactMonitorItems.Upload) + 1
            && CompactMonitor.Channels(Down) == 1 && CompactMonitor.Role(Down) == MonitorRole.Download && CompactMonitor.Role(Up) == MonitorRole.Upload
            && !CompactMonitor.HasValueChoice(Down) && !CompactMonitor.HasValueChoice(Up)
            && leave.IndexOf(Up) == leave.IndexOf(CompactMonitorItems.Charge) + 1 && leave.IndexOf(Down) == leave.IndexOf(Up) + 1
            && widths(Down) == 50 && widths(Up) == 50 && widths(CompactMonitorItems.Download) == 40);

        var snapshot = Snapshot(new NetworkSample(1_000, 2_000) { DownTotalBytes = 202_000_000, UpTotalBytes = 21_000_000, TotalPeriod = TrafficPeriod.Week });
        check("Traffic total: extracts per-direction bytes/period and returns null when missing or mismatched",
            CompactTraffic.Of(Down, snapshot) == 202_000_000 && CompactTraffic.Of(Up, snapshot) == 21_000_000
            && snapshot.Network.OrDefault?.TotalPeriod == TrafficPeriod.Week
            && CompactTraffic.Of(Down, null) is null && CompactTraffic.Of(Down, Snapshot(null)) is null
            && CompactTraffic.Of(Down, Snapshot(new NetworkSample(1, 1))) is null
            && CompactTraffic.Of(CompactMonitorItems.Download, snapshot) is null && CompactTraffic.Of(Cpu, snapshot) is null);
    }

    private static void Saved(Action<string, bool> check)
    {
        var old = SettingsMigrations.Read("""{"AppVersion":"1.3.1","CompactReadings":[{"Item":1},{"Item":2},{"Item":4},{"Item":8},{"Item":16,"Figures":["Total"]},{"Item":32},{"Item":128},{"Item":512},{"Item":1024},{"Item":2048}]}""");
        var readings = old.CompactReadings;
        var items = readings.Select(r => r.Item).ToList();
        var moved = SettingsMigrations.Read("""{"AppVersion":"1.3.1","CompactReadings":[{"Item":32},{"Item":2},{"Item":16}]}""").CompactReadings.Select(r => r.Item).ToList();
        check("Traffic migration: inserts hidden totals under their rates wherever dragged and drops legacy Total figure",
            items.IndexOf(Down) == items.IndexOf(CompactMonitorItems.Download) + 1 && items.IndexOf(Up) == items.IndexOf(CompactMonitorItems.Upload) + 1
            && !readings.Single(r => r.Item == Down).Visible && !readings.Single(r => r.Item == Up).Visible
            && moved.Take(5).SequenceEqual([CompactMonitorItems.Upload, Up, Cpu, CompactMonitorItems.Download, Down])
            && readings.Single(r => r.Item == CompactMonitorItems.Download).Figures is null);

        var settings = SettingsMigrations.Read("""{"AppVersion":"1.3.1"}""");
        settings.CompactReadings.Single(r => r.Item == Up).Visible = true;
        var again = SettingsMigrations.Read(JsonSerializer.Serialize(settings));
        var table = CompactMonitor.Normalize(null);
        CompactMonitor.Apply(table, CompactMonitorMode.Full);
        bool fullOff = !table.Single(r => r.Item == Down).Visible && !table.Single(r => r.Item == Up).Visible;
        table.Single(r => r.Item == Down).Visible = true;
        bool fullMatches = CompactMonitor.Preset(table) == CompactMonitorMode.Full;
        CompactMonitor.Apply(table, CompactMonitorMode.Brief);
        check("Traffic settings: visibility round-trips and Full/Brief presets leave traffic totals independent",
            again.CompactReadings.Single(r => r.Item == Up).Visible && !again.CompactReadings.Single(r => r.Item == Down).Visible
            && fullOff && fullMatches && table.Single(r => r.Item == Down).Visible && CompactMonitor.Preset(table) == CompactMonitorMode.Brief);
    }

    private static void Speech(Action<string, bool> check)
    {
        var download = MonitorSpeech.StripTotal(true, 202_000_000, TrafficPeriod.Week);
        check("Traffic accessibility includes amount/period, distinguishes direction, and is silent when null",
            download.Contains("202 MB") && download.Contains(TrafficPeriods.Name(TrafficPeriod.Week))
            && download != MonitorSpeech.StripTotal(false, 202_000_000, TrafficPeriod.Week)
            && MonitorSpeech.StripTotal(true, null, TrafficPeriod.Week) == "");
    }
}
