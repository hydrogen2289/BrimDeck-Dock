using BrimDeck.Core;
using BrimDeck.Core.Notices;

namespace BrimDeck;

// The weather's two alerts, as notices of BrimDeck's own that show once on the island: a new warning for the place the panel shows,
// and precipitation starting within two hours (from the minutes; a source without them gives no rain alert). Each runs after every
// fetch of the panel's place, by the page or in the background (WeatherLive), and only for that place.
internal static class WeatherNotices
{
    private static readonly string AppKey = NoticeKeys.Internal("weather");

    // Identifies BrimDeck's own weather warning notices (excluding short-term rain alerts) for deep-linking to WeatherView.
    internal static bool Owns(Notice? notice)
        => notice is { Origin: NoticeOrigin.Internal, Category: NoticeCategory.Warning }
            && string.Equals(notice.AppKey, AppKey, StringComparison.Ordinal);

    // What was alerted, kept in weather/alerted.json so that neither a restart nor a deleted notice brings an alert back: the
    // warnings given (each until it expires; one without an expiry while the source lists it and a day after), their last
    // alerted severity tones (for NWS/QWeather escalation detection), the places whose warnings were looked at once, and the
    // places whose current spell of precipitation was alerted.
    private sealed class Record
    {
        public Dictionary<string, DateTimeOffset> Warnings { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, WarningTone> WarningTones { get; set; } = new(StringComparer.Ordinal);
        public HashSet<string> Places { get; set; } = new(StringComparer.Ordinal);
        public HashSet<string> Rain { get; set; } = new(StringComparer.Ordinal);
    }
    private static readonly object RecordLock = new();
    private static readonly object WriteLock = new();
    private static Task _writes = Task.CompletedTask;
    private static Record? _record;
    private static string _recordRoot = "";
    private static string RecordPath => System.IO.Path.Combine(WeatherFiles.Root, "weather", "alerted.json");

    // Must be called while holding RecordLock.
    private static Record AlertedLocked()
    {
        string root = WeatherFiles.Root;
        if (_record is not null && _recordRoot == root) return _record;
        _record = null;
        _recordRoot = root;
        try { _record = System.IO.File.Exists(RecordPath) ? System.Text.Json.JsonSerializer.Deserialize<Record>(System.IO.File.ReadAllText(RecordPath)) : null; }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { }
        _record ??= new Record();
        _record.Warnings ??= new(StringComparer.Ordinal);
        _record.WarningTones ??= new(StringComparer.Ordinal);
        _record.Places ??= new(StringComparer.Ordinal);
        _record.Rain ??= new(StringComparer.Ordinal);
        return _record;
    }

    // Must be called while holding RecordLock; returns serialized JSON to flush after releasing the lock.
    private static string SnapshotJsonLocked(Record record, DateTimeOffset now)
    {
        foreach (var key in record.Warnings.Where(pair => pair.Value < now).Select(pair => pair.Key).ToList())
        {
            record.Warnings.Remove(key);
            record.WarningTones.Remove(key);
        }
        return System.Text.Json.JsonSerializer.Serialize(record);
    }

    private static void QueueWrite(string path, string json)
    {
        lock (WriteLock)
        {
            _writes = _writes.ContinueWith(_ => WeatherFiles.WriteAtomic(path, json), TaskScheduler.Default);
        }
    }

    internal static void PruneExpired()
    {
        string? json = null;
        string path = RecordPath;
        bool keep = (System.Windows.Application.Current as App)?.MemoryPlan.KeepCaches == true;
        lock (RecordLock)
        {
            if (_record is null) return;
            var now = DateTimeOffset.Now;
            bool removed = false;
            foreach (var key in _record.Warnings.Where(pair => pair.Value < now).Select(pair => pair.Key).ToList())
            {
                removed |= _record.Warnings.Remove(key);
                _record.WarningTones.Remove(key);
            }
            if (removed) json = System.Text.Json.JsonSerializer.Serialize(_record);
            if (!keep) _record = null;
        }
        if (json is not null) QueueWrite(path, json);
    }

    // Whether city is the place the panel shows: the chosen saved city, or, with none chosen, the located one.
    private static bool Shown(App app, City city)
    {
        var settings = app.Settings;
        return settings.WeatherSelected < 0 || settings.WeatherSelected >= settings.WeatherCities.Count || settings.WeatherCities[settings.WeatherSelected] == city;
    }

    internal static void Check(App app, City city, WeatherSnapshot snapshot)
    {
        if (!Shown(app, city)) return;
        if (snapshot.Sources.ContainsKey(nameof(WeatherDomain.Warning))) PostWarnings(app, city, snapshot.Warnings, snapshot.FetchedAt);
        CheckRain(app, city, snapshot);
    }

    // A warning is given once (Record); those in force when the place is first looked at are taken as known.
    internal static void PostWarnings(App app, City city, IEnumerable<WarningItem> warnings, DateTimeOffset? fetchedAt = null)
    {
        if (!app.Settings.NoticesEnabled || !app.Settings.Weather.Warnings || !Shown(app, city)) return;
        var now = DateTimeOffset.Now;
        string site = string.IsNullOrWhiteSpace(city.LocationId) ? "name:" + city.StorageKey() : "id:" + city.LocationId;
        var pending = new List<NoticeInput>();
        string? jsonToWrite = null;
        string path = RecordPath;

        lock (RecordLock)
        {
            var record = AlertedLocked();
            bool first = record.Places.Add(site);
            bool changed = first;
            foreach (var warning in WeatherText.Active(warnings, now, fetchedAt))
            {
                var seen = WeatherAlerted.See(record.Warnings, record.WarningTones, site, warning, now, out bool mutated);
                if (mutated) changed = true;
                if (seen != WarningSeen.New || first) continue;
                pending.Add(BuildWarningNotice(site, city, warning, now));
            }
            if (changed) jsonToWrite = SnapshotJsonLocked(record, now);
        }

        // Release RecordLock before disk I/O and UI posting.
        if (jsonToWrite is not null) QueueWrite(path, jsonToWrite);
        if (pending.Count == 0) return;
        void Emit() { foreach (var item in pending) app.Notices.Post(item); }
        if (app.Dispatcher is { } dispatcher && !dispatcher.CheckAccess()) dispatcher.BeginInvoke(Emit);
        else Emit();
    }

    internal static NoticeInput BuildWarningNotice(string site, City city, WarningItem warning, DateTimeOffset now)
    {
        string identity = WeatherAlerted.Key(site, warning);
        var key = "weather:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(identity)));
        var tone = WeatherText.Tone(warning);
        return new NoticeInput
        {
            Origin = NoticeOrigin.Internal, AppKey = AppKey, AppName = Loc.T("天气", "Weather"),
            IconRef = NoticeMarks.WarningRef(tone),
            InstanceKey = key, EventId = $"{key}:{(int)tone}",
            Title = WeatherText.WarningName(warning), Body = BuildNoticeBody(warning, now), Context = city.Brief,
            Category = NoticeCategory.Warning, Level = NoticeLevel.Glow, CreatedAt = now,
            Glow = Swatch(tone), Ink = Ink(tone)
        };
    }

    private static string BuildNoticeBody(WarningItem warning, DateTimeOffset now)
    {
        var parts = new List<string>(3);
        string status = WeatherText.WarningStatusText(warning, now);
        if (status.Length > 0) parts.Add(status);
        string text = (warning.Text ?? "").Trim();
        if (text.Length > 0) parts.Add(text);
        string guidance = (warning.Instruction ?? "").Trim();
        if (guidance.Length > 0) parts.Add(Loc.T("防御指引：", "Guidance: ") + guidance);
        return string.Join("\n", parts);
    }

    private static void CheckRain(App app, City city, WeatherSnapshot snapshot)
    {
        var now = WeatherClock.Now(snapshot);
        // Minutes that do not reach now say nothing: the record stays as it is.
        if (WeatherSummary.Outlook(snapshot, now) is not { } rain) return;
        string place = city.StorageKey();
        string? jsonToWrite = null;
        string path = RecordPath;
        bool shouldPost = false;

        lock (RecordLock)
        {
            var record = AlertedLocked();
            if (!rain.Any)
            {
                // Dry for the two hours the minutes cover, every bar with data: the spell is over.
                if (rain.Bars.All(bar => !double.IsNaN(bar)) && record.Rain.Remove(place))
                    jsonToWrite = SnapshotJsonLocked(record, DateTimeOffset.Now);
            }
            else if (rain.Raining)
            {
                if (record.Rain.Add(place))
                    jsonToWrite = SnapshotJsonLocked(record, DateTimeOffset.Now);
            }
            else if (record.Rain.Add(place))
            {
                jsonToWrite = SnapshotJsonLocked(record, DateTimeOffset.Now);
                shouldPost = app.Settings.NoticesEnabled && app.Settings.Weather.RainAlerts;
            }
        }

        if (jsonToWrite is not null) QueueWrite(path, jsonToWrite);
        if (!shouldPost) return;
        var input = new NoticeInput
        {
            Origin = NoticeOrigin.Internal, AppKey = AppKey, AppName = Loc.T("天气", "Weather"),
            IconRef = "glyph:cloud",
            InstanceKey = "weather:rain:" + place, Title = WeatherSummary.RainAlert(rain), Context = city.Brief,
            Category = NoticeCategory.Info, Level = NoticeLevel.Glow, CreatedAt = DateTimeOffset.Now, Unlisted = true,
            Glow = NoticeStyle.Swatches[0], Ink = "accent"
        };
        if (app.Dispatcher is { } dispatcher && !dispatcher.CheckAccess()) dispatcher.BeginInvoke(() => app.Notices.Post(input));
        else app.Notices.Post(input);
    }

    // The island's backlight for a warning: four distinct severity colors (Blue, Yellow, Orange, Red).
    // Yellow reuses WeatherText.AirColors[1] (#E2BD6E, same pastel family as NoticeStyle.Swatches) so Yellow -> Orange escalations visibly shift glow.
    internal static string Swatch(WarningTone tone) => tone switch
    {
        WarningTone.Red => NoticeTones.Error,
        WarningTone.Orange => NoticeTones.Warning,
        WarningTone.Yellow => WeatherText.AirColors[1],
        _ => NoticeStyle.Swatches[0]
    };

    // The color of a warning's words: the theme's accent, caution and danger, and the notices' orange for orange warnings.
    internal static string Ink(WarningTone tone) => tone switch
    {
        WarningTone.Yellow => "caution", WarningTone.Orange => NoticeTones.Warning, WarningTone.Red => "danger", _ => "accent"
    };
}
