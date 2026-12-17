using System.IO;
using System.Text.Json;
using System.Windows.Threading;
using BrimDeck.Core;

namespace BrimDeck;

// The background reading of the place the panel shows: the collapsed part's temperature, and the alerts (WeatherNotices), which need
// fresh warnings and minutes while the weather page is not open. One per selection, shared by the panels that ask for it
// (MainWindow.UpdateWeatherDemand). It asks only for the current conditions, the warnings and the minutes, through the same cache
// and request gate as the page, every 10 minutes (QWeather) or 15 (the others); a pass that got nothing new from the network is
// tried again sooner (WeatherPlan.Retry), and at once when the network comes back. What it did when a pass went wrong is in
// weather.log (WeatherLog). All leases and timer callbacks run on the application dispatcher.
internal sealed class WeatherLive
{
    internal sealed record WarningEntry(WarningTone Tone, string Name, DateTimeOffset? ExpireAt);
    internal sealed record WarningDigest(WarningTone Tone, int Count, string Summary, DateTimeOffset? NextExpireAt)
    {
        public WarningEntry[] Items { get; init; } = [];
        public DateTimeOffset? FetchedAt { get; init; }
    }
    internal sealed record Reading(string Name, double Temperature, double? Feels, int? Code, bool Day, DateTimeOffset At)
    {
        public WarningDigest? Warning { get; init; }
        public double? WindKmh { get; init; }
    }
    internal sealed record Selection(City? City, string Source, string Host, int Generation);

    private static DateTimeOffset? EffectiveExpiry(DateTimeOffset? expireAt, DateTimeOffset? fetchedAt)
        => expireAt ?? (fetchedAt is { } fetched ? fetched.AddHours(12) : null);

    internal static WarningDigest? DigestOf(IEnumerable<WarningItem> warnings, DateTimeOffset now, DateTimeOffset? fetchedAt = null)
    {
        var active = WeatherText.Active(warnings, now, fetchedAt);
        if (active.Length == 0) return null;
        var items = new WarningEntry[active.Length];
        DateTimeOffset? nextExpiry = null;
        for (int i = 0; i < active.Length; i++)
        {
            var w = active[i];
            items[i] = new WarningEntry(WeatherText.Tone(w), WeatherText.WarningName(w), w.ExpireTime);
            if (EffectiveExpiry(w.ExpireTime, fetchedAt) is { } exp && (nextExpiry is null || exp < nextExpiry))
                nextExpiry = exp;
        }
        return new WarningDigest(
            items[0].Tone,
            items.Length,
            items[0].Name + WeatherText.WarningCount(items.Length),
            nextExpiry)
        {
            Items = items,
            FetchedAt = fetchedAt
        };
    }

    internal static WarningDigest? ResolveWarning(WarningDigest? digest, DateTimeOffset now)
    {
        if (digest is null) return null;
        if (digest.Items is { Length: > 0 } items)
        {
            var remaining = new List<WarningEntry>(items.Length);
            DateTimeOffset? nextExpiry = null;
            foreach (var item in items)
            {
                var exp = EffectiveExpiry(item.ExpireAt, digest.FetchedAt);
                if (exp is { } e && e <= now) continue;
                remaining.Add(item);
                if (exp is { } e2 && (nextExpiry is null || e2 < nextExpiry)) nextExpiry = e2;
            }
            if (remaining.Count == 0) return null;
            if (remaining.Count == items.Length && nextExpiry == digest.NextExpireAt) return digest;
            var arr = remaining.ToArray();
            return new WarningDigest(arr[0].Tone, arr.Length, arr[0].Name + WeatherText.WarningCount(arr.Length), nextExpiry)
            {
                Items = arr,
                FetchedAt = digest.FetchedAt
            };
        }
        var legacyExp = EffectiveExpiry(digest.NextExpireAt, digest.FetchedAt);
        return legacyExp is { } lExp && lExp <= now ? null : digest;
    }

    private static bool WarningEquals(WarningDigest? a, WarningDigest? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;
        if (a.Tone != b.Tone || a.Count != b.Count || a.Summary != b.Summary
            || a.NextExpireAt != b.NextExpireAt || a.FetchedAt != b.FetchedAt)
            return false;
        var ia = a.Items ?? [];
        var ib = b.Items ?? [];
        return ia.SequenceEqual(ib);
    }
    private static readonly Dictionary<Selection, WeatherLive> Active = [];
    private static (City City, string Source, Reading Value)? _recent;
    private static (City City, DateTimeOffset At)? _lastLocation;
    private sealed record Saved(City City, string Source, Reading Value, DateTimeOffset? LocatedAt);
    private static string SavedPath => Path.Combine(WeatherFiles.Root, "weather", "compact-current.json");
    private static bool _restored;
    private bool _running;

    private static void Restore()
    {
        if (_restored) return;
        _restored = true;
        try
        {
            if (!File.Exists(SavedPath) || JsonSerializer.Deserialize<Saved>(File.ReadAllText(SavedPath)) is not { City: not null, Value: not null } saved ||
                !double.IsFinite(saved.Value.Temperature) || saved.Value.At > DateTimeOffset.UtcNow.AddMinutes(5)) return;
            _recent ??= (saved.City, saved.Source, saved.Value);
            if (saved.LocatedAt is { } at) _lastLocation ??= (saved.City, at);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
    }

    internal static void Located(City city) => _lastLocation = (city, DateTimeOffset.UtcNow);

    private static void Save(City city, string source, Reading reading, DateTimeOffset? locatedAt)
    {
        string path = SavedPath;
        var saved = new Saved(city, source, reading, locatedAt);
        _ = Task.Run(() => WeatherFiles.WriteAtomic(path, JsonSerializer.Serialize(saved)));
    }

    // After sleep: each reader runs a pass if one is due. network: the network came back, and the readers whose last pass got
    // nothing new read at once rather than wait for their retry; the others keep their plan, so a network that comes and goes
    // asks for nothing more.
    internal static void Wake(bool network = false)
    {
        int woken = 0;
        foreach (var live in Active.Values)
        {
            if (live._running) continue;
            if (network)
            {
                if (live._failures == 0) continue;
                live._failures = 0;
                live._next = default;
                woken++;
            }
            live.Schedule(TimeSpan.Zero);
        }
        if (woken > 0) WeatherLog.Note("network", $"network available, reading again ({woken})");
    }

    internal static void FromDetails(City city, string source, WeatherSnapshot snapshot)
    {
        if (System.Windows.Application.Current?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(() => FromDetails(city, source, snapshot));
            return;
        }
        if (snapshot.Current.ObservedAt is not { } at || snapshot.Temperature is not double temp || !double.IsFinite(temp)) return;
        bool hasWarningDomain = snapshot.Sources.ContainsKey(nameof(WeatherDomain.Warning)) || snapshot.Warnings.Length > 0;
        var digest = hasWarningDomain ? DigestOf(snapshot.Warnings, WeatherClock.Now(snapshot), snapshot.FetchedAt) : null;
        var reading = new Reading(city.Brief, temp, snapshot.Current.FeelsLike, snapshot.WeatherCode, snapshot.IsDay, at)
        {
            Warning = digest,
            WindKmh = snapshot.WindKmh
        };
        Reading? savedReading = null;
        bool CanApplyWarning(WarningDigest? current)
            => hasWarningDomain
                && (current?.FetchedAt is not { } prevWarnAt || snapshot.FetchedAt >= prevWarnAt)
                && !WarningEquals(current, digest);
        if (_recent is { } previous && previous.City == city && previous.Source == source && previous.Value.At > at)
        {
            // Older observation must never replace newer live weather metrics; only merge a non-stale authoritative warning update.
            if (CanApplyWarning(previous.Value.Warning))
            {
                savedReading = previous.Value with { Warning = digest };
                _recent = (city, source, savedReading);
            }
        }
        else
        {
            bool keepPrevWarning = _recent is { } prevSame && prevSame.City == city && prevSame.Source == source
                && (!hasWarningDomain || prevSame.Value.Warning?.FetchedAt is { } prevWarnAt && snapshot.FetchedAt < prevWarnAt);
            var effective = keepPrevWarning
                ? reading with { Warning = _recent!.Value.Value.Warning }
                : reading;
            savedReading = effective;
            _recent = (city, source, effective);
        }
        bool shown = false;
        foreach (var live in Active.Values.ToArray())
        {
            if (live.Key.Source != source || !live.Serves(city)) continue;
            shown = true;
            bool samePlace = live._latestCity is not null && WeatherPlan.SamePlace(live._latestCity, city);
            if (live.Takes(city, at))
            {
                bool keepLiveWarning = samePlace && live.Latest is not null
                    && (!hasWarningDomain || live.Latest.Warning?.FetchedAt is { } liveWarnAt && snapshot.FetchedAt < liveWarnAt);
                var nextReading = keepLiveWarning
                    ? reading with { Warning = live.Latest!.Warning }
                    : reading;
                live.Latest = nextReading;
                live._latestCity = city;
                savedReading ??= nextReading;
            }
            else if (samePlace && live.Latest is not null && CanApplyWarning(live.Latest.Warning))
            {
                live.Latest = live.Latest with { Warning = digest };
                savedReading ??= live.Latest;
            }
            else
            {
                continue;
            }
            live.UpdateDisplay();
            live.RescheduleIfIdle();
            live.Changed?.Invoke();
        }
        // A place the collapsed row shows is kept for the next start as its own readings are (Read): in the smooth mode with the
        // weather page on, it reads only through here. Another place the page shows does not replace it.
        if (shown && savedReading is not null)
            Save(city, source, savedReading, _lastLocation is { } located && WeatherPlan.SamePlace(located.City, city) ? located.At : null);
    }

    // Whether this reader shows the weather of a place: a chosen city is that city; the current location is where it was last
    // found, give or take what two locatings of the same place differ by.
    private bool Serves(City city) => _selection.City is { } chosen ? chosen == city : WeatherPlan.SamePlace(_located, city);

    // Whether a reading of a place observed at a time replaces the one held: it is newer, or the one held is of another place
    // (kept on show after a move until the new place has one).
    private bool Takes(City city, DateTimeOffset at) => Latest is not { } held || !WeatherPlan.SamePlace(_latestCity, city) || held.At < at;

    private readonly DispatcherTimer _timer = new(DispatcherPriority.Background);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Selection _selection;
    private Func<WeatherSettings> _settings;
    private event Action? Changed;
    private City? _located;
    private DateTimeOffset _locatedAt;
    private DateTimeOffset _next;
    // Passes in a row that got nothing new from the network or found no place (WeatherPlan.Retry).
    private int _failures;
    internal Reading? Latest { get; private set; }
    // The place Latest is of: after a move it stays on show until the new place has a reading.
    private City? _latestCity;
    internal Reading? Displayed { get; private set; }
    private DateTimeOffset _displayUntil;
    // How often it reads, by the memory mode: smooth every 10 minutes (QWeather) or 15 (the others), balanced every 15, saver every
    // 30; it locates every hour, every two in the saver mode.
    private static MemoryMode Mode => (System.Windows.Application.Current as App)?.Settings.MemoryMode ?? MemoryMode.Balanced;
    internal TimeSpan Interval => WeatherPlan.Interval(Mode, _selection.Source);
    private static TimeSpan LocateEvery => WeatherPlan.LocateEvery(Mode);

    // The last reading kept for a selection: of the chosen city, or of the place last found for the current location.
    private static (City City, Reading Value)? CachedReading(Selection selection) =>
        _recent is { } cached && cached.Source == selection.Source &&
        (selection.City is { } chosen ? cached.City == chosen : WeatherPlan.SamePlace(cached.City, _lastLocation?.City))
            ? (cached.City, cached.Value) : null;

    internal static Reading? ForPreview(Selection selection)
    {
        Restore();
        var cached = CachedReading(selection);
        return ChooseReading(cached?.City, selection.Source, cached?.Value, DateTimeOffset.UtcNow, out _);
    }

    // Only the displayed value can come from the forecast. Latest and compact-current.json always keep the observation.
    internal static Reading? ChooseReading(City? city, string source, Reading? observation, DateTimeOffset now, out DateTimeOffset until)
    {
        until = DateTimeOffset.MaxValue;
        if (city is null || observation is null) return observation;
        WarningDigest? activeWarning = ResolveWarning(observation.Warning, now);
        Reading BaseReading() => WarningEquals(activeWarning, observation.Warning) ? observation : observation with { Warning = activeWarning };
        DateTimeOffset ClampUntil(DateTimeOffset candidate)
            => activeWarning?.NextExpireAt is { } exp && exp < candidate ? exp : candidate;

        until = ClampUntil(observation.At.AddHours(2));
        if (now < observation.At.AddHours(2)) return BaseReading();

        HourPoint? point = source is WeatherSettings.AutoSource or XiaomiSource.Id ? XiaomiSource.CachedHour(city, now) : null;
        WeatherSnapshot? snapshot = null;
        if (point is null) WeatherData.TryReadSnapshot(WeatherData.CacheKey(city, source), out snapshot);
        var local = now.ToOffset(point is not null ? TimeSpan.FromHours(8) : WeatherClock.Offset(snapshot?.TimeZoneId ?? city.TimeZoneId, city, now));
        var hour = new DateTimeOffset(local.Year, local.Month, local.Day, local.Hour, 0, 0, local.Offset);
        until = ClampUntil(hour.AddHours(1));
        string key = hour.ToString("yyyy-MM-ddTHH:mm", System.Globalization.CultureInfo.InvariantCulture);
        if (point?.Temperature is null)
            point = snapshot?.Hours.FirstOrDefault(h => h.Time == key && h.Temperature is { } t && double.IsFinite(t));
        if (point?.Temperature is not { } temperature || !double.IsFinite(temperature)) return BaseReading();
        bool day = WeatherPhenomenon.SolarIsDay(city.Latitude, city.Longitude, now);
        return new Reading(observation.Name, temperature, point.FeelsLike, point.Code, day, hour)
        {
            Warning = activeWarning,
            WindKmh = point.WindKmh ?? observation.WindKmh
        };
    }

    private void UpdateDisplay() => Displayed = ChooseReading(_latestCity ?? _selection.City ?? _located, _selection.Source, Latest, DateTimeOffset.UtcNow, out _displayUntil);
    internal Selection Key => _selection;

    private WeatherLive(Selection selection, Func<WeatherSettings> settings)
    {
        Restore();
        _selection = selection;
        _settings = settings;
        if (selection.City is null && _lastLocation is { } location)
        {
            _located = location.City;
            _locatedAt = location.At;
        }
        if (CachedReading(selection) is { } cached)
        {
            Latest = cached.Value;
            _latestCity = cached.City;
            _next = cached.Value.At + Interval;
            if (selection.City is null && DateTimeOffset.UtcNow - _locatedAt >= LocateEvery) _next = default;
        }
        _timer.Tick += Tick;
        UpdateDisplay();
        Schedule(TimeSpan.Zero);
    }

    internal static WeatherLive Acquire(Selection key, Func<WeatherSettings> settings, Action changed)
    {
        if (!Active.TryGetValue(key, out var live)) Active[key] = live = new(key, settings);
        live._settings = settings;
        live.Changed += changed;
        return live;
    }

    internal void Release(Action changed)
    {
        Changed -= changed;
        if (Changed is not null) return;
        Active.Remove(_selection);
        _timer.Stop();
        _timer.Tick -= Tick;
        _lifetime.Cancel();
        _lifetime.Dispose();
    }

    private void Schedule(TimeSpan wait)
    {
        _timer.Interval = wait > TimeSpan.FromMilliseconds(50) ? wait : TimeSpan.FromMilliseconds(50);
        _timer.Start();
    }

    // Re-arms the background timer after an out-of-band display update (e.g. page-pushed warning with an earlier expiry)
    // without disturbing _next or triggering a duplicate fetch when _next is still in the future.
    private void RescheduleIfIdle()
    {
        if (_running || _lifetime.IsCancellationRequested) return;
        var target = _next != default && _next < _displayUntil ? _next : _displayUntil;
        if (target < DateTimeOffset.MaxValue)
            Schedule(target - DateTimeOffset.UtcNow);
    }

    private async void Tick(object? sender, EventArgs args)
    {
        _timer.Stop();
        _running = true;
        var token = _lifetime.Token;
        var now = DateTimeOffset.UtcNow;
        // Why a pass that ran got nothing new, for the log.
        string? missed = null;
        try
        {
            if (_next > now) return;
            var settings = _settings();
            // What the cache holds is taken only when it is not about to expire: the next pass is set from this pass's start, while
            // the cache's entries are dated when their answers came back, so an entry kept as long as the interval would still be
            // in date by a few seconds and the reading would come up to date only every other pass.
            using var ahead = WeatherCache.Ahead(WeatherPlan.Ahead);
            if (_selection.City is null && (_located is null || now - _locatedAt >= LocateEvery))
            {
                // Locating has a time of its own, so a slow one (Windows' position, then the names on a poor network) does not
                // use up the reading's.
                City? located = null;
                using (var locating = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    locating.CancelAfter(WeatherPlan.LocateLimit);
                    try { located = await WeatherData.LocateAsync(settings, locating.Token); }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
                }
                token.ThrowIfCancellationRequested();
                if (located is not null)
                {
                    // A move keeps the reading on show until the new place has one (Takes); it is no longer cleared (#496).
                    if (_located is { } before && !WeatherPlan.SamePlace(before, located))
                        WeatherLog.Note("moved", FormattableString.Invariant($"current location moved {Geo.DistanceKm(before.Latitude, before.Longitude, located.Latitude, located.Longitude):0.0} km"));
                    _located = located;
                    _locatedAt = now;
                    _lastLocation = (located, now);
                }
                else WeatherLog.Note("locate", _located is null ? "current location not found, nothing to read" : "current location not found, reading the last place");
            }
            var city = _selection.City ?? _located;
            if (city is null) missed = "no place";
            else if (WeatherSources.Find(_selection.Source)?.CanServe(city, settings) != true) missed = "source not set up";
            else
            {
                using var request = CancellationTokenSource.CreateLinkedTokenSource(token);
                request.CancelAfter(TimeSpan.FromSeconds(40));
                var app = System.Windows.Application.Current as App;
                bool notices = app?.Settings.NoticesEnabled == true;
                // Only what is in use: the current conditions for a collapsed part showing the weather, the warnings and the minutes
                // for their alerts. Each is asked of the source that gives it for this place (WeatherSources.Owner: Xiaomi Weather or
                // Open-Meteo by Automatic, the US National Weather Service for a US place's warnings); a kind no source gives is not
                // asked for. In the smooth mode with the weather page on, the page's whole data is brought up to date too (each kind
                // by its own lifetime in the cache), so the page opens on current data.
                bool badge = app?.Decks.Any(deck => deck.ShowsWeatherBadge) == true;
                var need = new List<WeatherDomain>();
                if (badge) need.Add(WeatherDomain.Current);
                // Keep collapsed badge warning dots accurate (including clearing Xiaomi warnings that have no expiry) even when toast alerts are off.
                if (badge || notices && settings.Warnings) need.Add(WeatherDomain.Warning);
                if (notices && settings.RainAlerts) need.Add(WeatherDomain.Minutely);
                bool failed = false;
                if (app is not null && Mode == MemoryMode.Smooth && app.Settings.WeatherPage)
                {
                    var (snapshot, fresh) = await WeatherData.CurrentAsync(city, settings, _selection.Source, request.Token);
                    if (fresh) WeatherData.SaveSnapshot(WeatherData.CacheKey(city, _selection.Source), snapshot, _selection.City is null ? WeatherData.CacheKey(city, _selection.Source) : null);
                    failed = !fresh;
                    need.Clear();
                }
                WeatherPart? part = null;
                Dictionary<string, string> sources = [];
                WeatherCache.Outcome? outcome = null;
                if (need.Count > 0)
                {
                    // Whether anything came from the network: offline, the cache stands in with its outdated copies (the current
                    // conditions of hours ago), which may be shown but are not a reading of now.
                    using (WeatherCache.Watch(out outcome))
                    {
                        (part, sources) = await WeatherAggregator.FetchPartAsync(city, settings, _selection.Source, need, request.Token);
                        failed |= outcome.Failed;
                    }
                }
                // What came back is used even when the reading's time ran out meanwhile.
                token.ThrowIfCancellationRequested();
                bool sameAsLatest = _latestCity is not null && WeatherPlan.SamePlace(_latestCity, city);
                DateTimeOffset warningFetchedAt = failed
                    ? (outcome?.OutdatedAt ?? (sameAsLatest ? Latest?.Warning?.FetchedAt : null) ?? now)
                    : now;
                if (app is not null && part is not null)
                {
                    var view = new WeatherSnapshot
                    {
                        Name = city.Name, FetchedAt = warningFetchedAt, TimeZoneId = part.TimeZone ?? city.TimeZoneId ?? "", UtcOffsetMinutes = (int)Math.Round(Geo.UtcOffsetHours(city) * 60),
                        Current = part.Current ?? new(), Minutes = [.. part.Minutes ?? []], MinuteSummary = part.MinuteSummary ?? "", Warnings = [.. part.Warnings ?? []],
                        Sources = sources
                    };
                    WeatherNotices.Check(app, city, view);
                }
                bool canApplyTickWarning = part?.Warnings is not null
                    && (!sameAsLatest || Latest?.Warning?.FetchedAt is not { } prevWarnAt || warningFetchedAt >= prevWarnAt);
                WarningDigest? digest = canApplyTickWarning
                    ? DigestOf(part!.Warnings!, now, warningFetchedAt)
                    : (sameAsLatest ? Latest?.Warning : null);
                if (part?.Current is { Temperature: double temp } current && double.IsFinite(temp))
                {
                    var at = current.ObservedAt ?? now;
                    if (Takes(city, at))
                    {
                        Latest = new Reading(city.Brief, temp, current.FeelsLike, current.Code, current.IsDay ?? WeatherPhenomenon.SolarIsDay(city.Latitude, city.Longitude, now), at)
                        {
                            Warning = digest,
                            WindKmh = current.WindKmh
                        };
                        _latestCity = city;
                        _recent = (city, _selection.Source, Latest);
                        // An outdated copy is shown but not kept as the last reading: the file keeps what was last read.
                        if (!failed) Save(city, _selection.Source, Latest, _selection.City is null ? _locatedAt : null);
                    }
                    else if (sameAsLatest && canApplyTickWarning && Latest is not null && !WarningEquals(Latest.Warning, digest))
                    {
                        Latest = Latest with { Warning = digest };
                        _recent = (_latestCity!, _selection.Source, Latest);
                        if (!failed) Save(_latestCity!, _selection.Source, Latest, _selection.City is null ? _locatedAt : null);
                    }
                }
                else if (Latest is not null && sameAsLatest && canApplyTickWarning && !WarningEquals(Latest.Warning, digest))
                {
                    Latest = Latest with { Warning = digest };
                    _recent = (_latestCity!, _selection.Source, Latest);
                    if (!failed) Save(_latestCity!, _selection.Source, Latest, _selection.City is null ? _locatedAt : null);
                }
                if (failed) missed = Latest is { } shown ? $"nothing new from the network, showing the reading of {WeatherLog.Clock(shown.At)}" : "nothing new from the network, no reading to show";
                else
                {
                    // A pass that ran to its end waits the interval, whatever it asked for.
                    if (_failures > 0) WeatherLog.Note("recovered", $"reading again after {_failures} pass(es) without one");
                    _failures = 0;
                    _next = now + Interval;
                }
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { missed = "timed out"; }
        catch (OperationCanceledException) { }
        catch (Exception ex) { missed = ex.GetType().Name; System.Diagnostics.Debug.WriteLine(ex.Message); }
        finally
        {
            _running = false;
            if (!token.IsCancellationRequested)
            {
                // A pass that got nothing new is tried again sooner than the interval, less often the longer it lasts.
                if (_next <= now)
                {
                    _failures++;
                    _next = now + WeatherPlan.Retry(_failures, Interval);
                    WeatherLog.Note("missed", $"{missed ?? "no reading"}; next try in {(_next - now).TotalMinutes:0} min");
                }
                UpdateDisplay();
                Schedule((_next < _displayUntil ? _next : _displayUntil) - DateTimeOffset.UtcNow);
                Changed?.Invoke();
            }
        }
    }
}
