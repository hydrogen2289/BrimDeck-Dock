namespace BrimDeck.Core;

// What a warning in force is to the record of those alerted (WeatherNotices keeps it in weather/alerted.json).
public enum WarningSeen
{
    // Not in the record, or its record ran out before now (the same office issuing the same event again days later): alerted.
    New,
    // In the record and still running: not alerted again.
    Known,
    // In the record, and an update runs it longer: kept known for as long, not alerted again.
    Extended
}

// The record of alerted warnings: which warnings are one, and whether one in force is new to it. Each warning's key is kept until
// the warning expires.
public static class WeatherAlerted
{
    // Whether a warning comes from the US National Weather Service (its identifiers are under the US's OID).
    public static bool FromNws(WarningItem warning) => warning.Id.Contains("urn:oid:2.49.0.1.840", StringComparison.Ordinal);

    // Whether a warning comes from Xiaomi Weather: its alertId is "weathercn:<place>-<issue time in ms>-<kind and color>"
    // (snapshots of 2026-12-02).
    public static bool FromXiaomi(WarningItem warning) => warning.Id.StartsWith("weathercn:", StringComparison.Ordinal);

    // One warning however its text or expiry is revised: the source's number, else the place, kind, level and issue time.
    // The National Weather Service gives a warning a new number with each update, so its warnings are one by the place, the event
    // and the office that issued it (the warning's start is not among what the source passes on). Xiaomi's number carries the issue
    // time, which a reissue changes, so its warnings are one by the place, the kind and the level: a new level is a new warning.
    public static string Key(string site, WarningItem warning)
    {
        if (FromNws(warning)) return string.Join("|", site, "nws", warning.Type, warning.Sender);
        if (FromXiaomi(warning)) return string.Join("|", site, "xiaomi", warning.Type, warning.Level);
        return warning.Id.Length > 0 ? site + "|" + warning.Id
            : string.Join("|", site, warning.Type, warning.Level, warning.IssuedAt?.ToString("O", System.Globalization.CultureInfo.InvariantCulture) ?? warning.Title);
    }

    // A warning without an expiry is kept this long after a look, and renewed at a look that finds less than a day left: it stays
    // known as long as the source lists it and at least a day after, and the record is written about twice a day, not at every fetch.
    private static readonly TimeSpan Keep = TimeSpan.FromHours(36);
    private static readonly TimeSpan Renew = TimeSpan.FromDays(1);

    // Until when the record keeps a warning in force, given what it keeps now (known): until the warning expires, or for one without
    // an expiry (Xiaomi gives none) as long as the source lists it and a day after.
    public static DateTimeOffset Until(WarningItem warning, DateTimeOffset? known, DateTimeOffset now)
    {
        if (warning.ExpireTime is { } expiry) return expiry;
        return known is { } kept && kept - now >= Renew ? kept : now + Keep;
    }

    // Looks a warning in force up in the record at now and writes it there until it expires: a record that ran out before now is
    // a warning of the past, and this one is new.
    public static WarningSeen See(IDictionary<string, DateTimeOffset> record, string key, DateTimeOffset until, DateTimeOffset now)
    {
        if (record.TryGetValue(key, out var known) && known >= now)
        {
            if (until <= known) return WarningSeen.Known;
            record[key] = until;
            return WarningSeen.Extended;
        }
        record[key] = until;
        return WarningSeen.New;
    }

    // Lifecycle-aware check that handles QWeather supersedes chains (transferring known status on same-level updates,
    // re-alerting on severity escalation) and NWS severity escalations without changing the stable base Key format.
    public static WarningSeen See(
        IDictionary<string, DateTimeOffset> record,
        IDictionary<string, WarningTone>? tones,
        string site,
        WarningItem warning,
        DateTimeOffset now)
        => See(record, tones, site, warning, now, out _);

    public static WarningSeen See(
        IDictionary<string, DateTimeOffset> record,
        IDictionary<string, WarningTone>? tones,
        string site,
        WarningItem warning,
        DateTimeOffset now,
        out bool mutated)
    {
        mutated = false;
        string key = Key(site, warning);
        var currentTone = WeatherText.Tone(warning);
        DateTimeOffset? known = record.TryGetValue(key, out var existing) && existing >= now ? existing : null;

        // QWeather update chain: transfer active record from superseded IDs unless severity escalated.
        if (known is null && warning.SupersedesIds is { Length: > 0 } supIds)
        {
            bool matchedAny = false;
            DateTimeOffset maxOldUntil = DateTimeOffset.MinValue;
            bool hasOldTone = false;
            WarningTone maxOldTone = WarningTone.Blue;
            foreach (var rawId in supIds)
            {
                if (string.IsNullOrWhiteSpace(rawId)) continue;
                string oldKey = site + "|" + rawId.Trim();
                if (record.TryGetValue(oldKey, out var oldUntil) && oldUntil >= now)
                {
                    matchedAny = true;
                    if (oldUntil > maxOldUntil) maxOldUntil = oldUntil;
                    if (tones is not null && tones.TryGetValue(oldKey, out var oldTone))
                    {
                        if (!hasOldTone || oldTone > maxOldTone) { maxOldTone = oldTone; hasOldTone = true; }
                    }
                    record.Remove(oldKey);
                    tones?.Remove(oldKey);
                }
            }
            if (matchedAny)
            {
                bool escalated = hasOldTone && currentTone > maxOldTone;
                DateTimeOffset nextUntil = Until(warning, maxOldUntil, now);
                record[key] = nextUntil;
                if (tones is not null) tones[key] = currentTone;
                mutated = true;
                if (escalated) return WarningSeen.New;
                return nextUntil > maxOldUntil ? WarningSeen.Extended : WarningSeen.Known;
            }
        }

        // NWS severity escalation on the same event/sender key re-alerts immediately.
        if (known is not null && FromNws(warning) && tones is not null
            && tones.TryGetValue(key, out var prevTone) && currentTone > prevTone)
        {
            DateTimeOffset nextUntil = Until(warning, known, now);
            record[key] = nextUntil;
            tones[key] = currentTone;
            mutated = true;
            return WarningSeen.New;
        }

        DateTimeOffset until = Until(warning, known, now);
        var seen = See(record, key, until, now);
        if (seen != WarningSeen.Known) mutated = true;
        if (tones is not null && (!tones.TryGetValue(key, out var storedTone) || storedTone != currentTone))
        {
            tones[key] = currentTone;
            mutated = true;
        }
        return seen;
    }
}
