using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;

namespace BrimDeck.Core;

// Shared DB/WAL/file stamp cache for SQLite-backed usage readers (OpenCode, MiMo, QwenWork, Qoder, Hermes, ZCode).
// Real SQLite files are at least one page (>= 512 bytes); files under 100 bytes bypass the cache so 0-byte test fixtures never false-hit.
internal sealed class SqliteUsageCache
{
    internal readonly record struct FileStamp(long Length, long WriteTicks);
    internal readonly record struct DbStamp(long DbLength, long DbWriteTicks, bool HasWal, long WalLength, long WalWriteTicks);
    private sealed record Entry(ProviderId Provider, object Key, object Value);

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);

    internal static FileStamp? ReadFileStamp(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? new FileStamp(info.Length, info.LastWriteTimeUtc.Ticks) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static DbStamp? ReadDbStamp(string database)
    {
        var db = ReadFileStamp(database);
        if (db is null || db.Value.Length < 100) return null;
        var wal = ReadFileStamp(database + "-wal");
        return wal is { } w
            ? new DbStamp(db.Value.Length, db.Value.WriteTicks, true, w.Length, w.WriteTicks)
            : new DbStamp(db.Value.Length, db.Value.WriteTicks, false, 0, 0);
    }

    internal bool TryGet<TKey, TValue>(string slot, TKey key, out TValue value) where TKey : notnull
    {
        if (_entries.TryGetValue(slot, out var entry) && Equals(entry.Key, key) && entry.Value is TValue typed)
        {
            value = typed;
            return true;
        }
        value = default!;
        return false;
    }

    internal void Set<TKey, TValue>(ProviderId provider, string slot, TKey key, TValue value) where TKey : notnull where TValue : notnull
        => _entries[slot] = new Entry(provider, key, value);

    internal void Remove(ProviderId provider)
    {
        foreach (var pair in _entries)
            if (pair.Value.Provider == provider) _entries.TryRemove(pair.Key, out _);
    }

    internal void Clear() => _entries.Clear();
}

// Shared SQLite query & row-parsing helpers for OpenCode and its forks (MiMo Code, QwenWork).
internal static class OpenCodeSqliteReader
{
    internal sealed record CachedRows(List<TokenEntry> Entries, int Sessions, bool Complete, DateTimeOffset? NextFuture);

    internal static long ParseCount(string? text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value)
            ? (long)Math.Clamp(value, 0, 1e15) : 0;

    internal static decimal? ParseCost(string? text, bool requirePositive = false) =>
        decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var amount) && (requirePositive ? amount > 0 : amount >= 0)
            ? amount : null;

    internal static bool TryParseMillis(string? text, out DateTimeOffset time)
    {
        if (long.TryParse(text, out var millis))
        {
            try { time = DateTimeOffset.FromUnixTimeMilliseconds(millis).ToLocalTime(); return true; }
            catch (ArgumentOutOfRangeException) { }
        }
        time = default;
        return false;
    }

    internal static CachedRows BuildResult(IEnumerable<TokenEntry> parsed, IEnumerable<string?[]> rows, DateTimeOffset start, DateTimeOffset now, bool complete)
    {
        var entries = new List<TokenEntry>();
        DateTimeOffset? nextFuture = null;
        foreach (var e in parsed)
        {
            if (e.Total <= 0) continue;
            if (e.Time > now) { if (nextFuture is null || e.Time < nextFuture) nextFuture = e.Time; continue; }
            if (e.Time >= start) entries.Add(e);
        }
        entries.Sort((a, b) => a.Time.CompareTo(b.Time));
        var sessions = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows)
            if (row.Length > 1 && row[1] is { } sid) sessions.Add(sid);
        return new CachedRows(entries, sessions.Count, complete, nextFuture);
    }
}

// The OpenCode sign-in that reads the Go allowance: an OAuth access token from signing in to OpenCode Console, or an API key;
// when the token expires; and the Console workspace (orgID) and address it signed in to. Held in memory only and never shown.
public sealed record OpenCodeCredential(string Token, DateTimeOffset? ExpiresAt, string Workspace, string Server)
{
    public bool Expired(DateTimeOffset now) => ExpiresAt is { } expires && expires <= now;
    public override string ToString() => nameof(OpenCodeCredential);
}

// OpenCode 1.x and 2.x, the CLI and the desktop app alike, keep their data in $XDG_DATA_HOME\opencode, otherwise
// %USERPROFILE%\.local\share\opencode, in one SQLite database: opencode.db, or OPENCODE_DB (a path relative to that folder or
// absolute). The desktop app runs its own copy of the CLI as its server, so both write the same database.
//   - Sign-in: 2.x keeps it in the credential table, one row per connection, value a JSON object: { type: "oauth", access,
//     refresh, expires (ms), metadata: { server, orgID, ... } } or { type: "key", key }. Signing in to OpenCode Console is
//     the active row of integration "opencode". 1.x kept API keys in auth.json ({ "<provider>": { type: "api", key } }).
//   - Records: 2.x writes each model response to session_message (type "assistant", data { model: { id, providerID },
//     cost, tokens: { input, output, reasoning, cache: { read, write } } }); 1.x writes them to message (data with role
//     "assistant", modelID, providerID, and the same cost and tokens). Moving to 2.x leaves the 1.x tables as they were and
//     does not copy them, so both are read. input excludes the cache, and reasoning is billed as output but not counted in
//     output. cost is what OpenCode charges at its own list prices; for Go models it is what the request counted against the
//     allowance, and 0 for free models. A failed response has no tokens. A session also counts the request that names it,
//     which has no record of its own and is not read.
// The token is used as it is and never renewed: OpenCode renews it while in use (it lasts 30 days).
public static class OpenCodeUsage
{
    public const string DefaultServer = "https://opencode.ai/console";
    public static string DataFolder(string home, string? xdgData) =>
        Path.Combine(!string.IsNullOrWhiteSpace(xdgData) && Path.IsPathFullyQualified(xdgData) ? xdgData : Path.Combine(home, ".local", "share"), "opencode");
    public static string Database(string data, string? custom) =>
        string.IsNullOrWhiteSpace(custom) || custom == ":memory:" ? Path.Combine(data, "opencode.db") : Path.GetFullPath(Path.Combine(data, custom));

    // The active OpenCode Console connection, an OAuth sign-in before an API key; otherwise an OpenCode Go or OpenCode API key
    // that 1.x keeps in auth.json. Null when there is none.
    public static OpenCodeCredential? ReadCredential(IDesktopSources desktop, string database, string data)
        => ReadCredential(desktop, database, data, null);

    internal static OpenCodeCredential? ReadCredential(IDesktopSources desktop, string database, string data, SqliteUsageCache? cache)
    {
        var authPath = Path.Combine(data, "auth.json");
        var dbStamp = cache is not null ? SqliteUsageCache.ReadDbStamp(database) : null;
        var authStamp = cache is not null ? SqliteUsageCache.ReadFileStamp(authPath) : null;
        var cacheSlot = "opencode:cred:" + database;
        if (cache is not null && (dbStamp is not null || authStamp is not null)
            && cache.TryGet(cacheSlot, (dbStamp, authStamp), out CachedCredential cachedCred))
            return cachedCred.Value;

        var rows = desktop.QueryDatabase(database, "SELECT value FROM credential WHERE active = 1 AND integration_id = 'opencode' ORDER BY time_updated DESC") ?? [];
        var found = rows.Select(row => Parse(row.FirstOrDefault())).Where(c => c is not null).OrderByDescending(c => c!.ExpiresAt is not null).FirstOrDefault();
        if (found is null)
        {
            try
            {
                using var auth = SharedFile.ReadJson(authPath);
                foreach (var name in new[] { "opencode-go", "opencode" })
                {
                    var entry = auth?.RootElement.Get(name) ?? default;
                    if (entry.Get("type").Text() == "api" && entry.Get("key").Text().Trim() is { Length: > 0 } key) { found = new(key, null, "", DefaultServer); break; }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        }
        if (cache is not null && (dbStamp is not null || authStamp is not null))
            cache.Set(ProviderId.OpenCode, cacheSlot, (dbStamp, authStamp), new CachedCredential(found));
        return found;
    }

    private sealed record CachedCredential(OpenCodeCredential? Value);

    public static OpenCodeCredential? Parse(string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        try
        {
            using var doc = JsonDocument.Parse(value);
            var root = doc.RootElement; var metadata = root.Get("metadata");
            var server = metadata.Get("server").Text() is { Length: > 0 } text ? text : DefaultServer;
            var workspace = metadata.Get("orgID").Text();
            return root.Get("type").Text() switch
            {
                "oauth" when root.Get("access").Text() is { Length: > 0 } token => new(token, root.Get("expires").Date(), workspace, server),
                "key" when root.Get("key").Text() is { Length: > 0 } key => new(key, null, workspace, server),
                _ => null
            };
        }
        catch (JsonException) { return null; }
    }

    // The Go allowance is read from the inference API, which shares the Console's origin. Sign-ins saved before August 2026
    // name the retired console.opencode.ai, which maps onto opencode.ai. Only an HTTPS address is used.
    public static Uri? UsageAddress(string server)
    {
        if (!Uri.TryCreate(server, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return null;
        var host = uri.Host.Equals("console.opencode.ai", StringComparison.OrdinalIgnoreCase) ? "opencode.ai" : uri.Host;
        return new UriBuilder(Uri.UriSchemeHttps, host, uri.IsDefaultPort ? -1 : uri.Port, "/zen/go/v1/usage").Uri;
    }

    // GET /zen/go/v1/usage: { usage: { rolling, weekly, monthly: { status: "ok" | "rate-limited", percent, resetsAt } } }.
    // The rolling window is 5 hours; a workspace without Go is refused with HTTP 403. The answer does not say whether the
    // plan is Go or Go Plus: each percentage is of that plan's own limit.
    public static List<Quota> Allowance(JsonElement root, out bool limited)
    {
        var quotas = new List<Quota>(); limited = false;
        var usage = root.Get("usage");
        foreach (var (name, label, minutes) in new[] { ("rolling", "5 小时额度", (int?)300), ("weekly", "每周额度", 7 * 24 * 60), ("monthly", "每月额度", null) })
        {
            var meter = usage.Get(name);
            if (meter.Get("percent").Number() is not { } percent) continue;
            limited |= meter.Get("status").Text() == "rate-limited";
            quotas.Add(new(label, Math.Clamp(percent, 0, 100), meter.Get("resetsAt").Date(), minutes));
        }
        return quotas;
    }

    public static void Read(ProviderSnapshot snapshot, IDesktopSources desktop, string database, DateTimeOffset start, DateTimeOffset now)
        => Read(snapshot, desktop, database, start, now, null);

    internal static void Read(ProviderSnapshot snapshot, IDesktopSources desktop, string database, DateTimeOffset start, DateTimeOffset now, SqliteUsageCache? cache)
    {
        snapshot.UsageAvailable = File.Exists(database);
        if (!snapshot.UsageAvailable) { snapshot.UsageNote = Loc.T("未找到本机 OpenCode 记录。", "No local OpenCode records were found."); return; }
        var stamp = cache is not null ? SqliteUsageCache.ReadDbStamp(database) : null;
        var slot = "opencode:tokens:" + database;
        if (cache is not null && stamp is { } s && cache.TryGet(slot, (s, start), out OpenCodeSqliteReader.CachedRows cached)
            && (cached.NextFuture is null || now < cached.NextFuture))
        {
            Apply(snapshot, cached, start);
            return;
        }
        var tables = desktop.QueryDatabase(database, "SELECT name FROM sqlite_master WHERE type = 'table' AND name IN ('session_message', 'message')")?
            .Select(row => row[0]).ToHashSet();
        if (tables is null) { snapshot.UsageComplete = false; snapshot.UsageNote = Loc.T("OpenCode 记录暂时无法读取。", "The OpenCode records cannot be read right now."); return; }
        var since = start.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        const string Fields = "id, session_id, time_created, json_extract(data, '$.model.id'), json_extract(data, '$.modelID'), json_extract(data, '$.tokens.input'), " +
            "json_extract(data, '$.tokens.cache.read'), json_extract(data, '$.tokens.cache.write'), json_extract(data, '$.tokens.output'), json_extract(data, '$.tokens.reasoning'), json_extract(data, '$.cost')";
        var rows = new List<string?[]>();
        bool complete = true;
        void Query(string table, string where)
        {
            if (!tables.Contains(table)) return;
            if (desktop.QueryDatabase(database, $"SELECT {Fields} FROM {table} WHERE {where} AND time_created >= {since}") is { } found) rows.AddRange(found);
            else complete = false;
        }
        Query("session_message", "type = 'assistant'");
        Query("message", "json_extract(data, '$.role') = 'assistant'");
        var built = OpenCodeSqliteReader.BuildResult(Parse(rows), rows, start, now, complete);
        if (cache is not null && stamp is { } st && complete) cache.Set(ProviderId.OpenCode, slot, (st, start), built);
        Apply(snapshot, built, start);
    }

    private static void Apply(ProviderSnapshot snapshot, OpenCodeSqliteReader.CachedRows result, DateTimeOffset start)
    {
        snapshot.Entries = result.Entries;
        snapshot.UsageComplete = result.Complete;
        snapshot.UsageNote = Loc.T($"本机 OpenCode {start.LocalDateTime:yyyy-MM-dd} 起 · {result.Sessions} 个会话 · {result.Entries.Count} 次模型请求",
            $"Local OpenCode since {start.LocalDateTime:yyyy-MM-dd} · " + Loc.Count(result.Sessions, "session", "sessions") + " · " + Loc.Count(result.Entries.Count, "model request", "model requests"));
        if (!result.Complete) snapshot.UsageNote += Loc.T(" · 部分记录未能读取", " · Some records could not be read");
    }

    // Rows of: id, session, time (ms), model (2.x), model (1.x), input, cache read, cache write, output, reasoning, cost.
    public static IEnumerable<TokenEntry> Parse(IEnumerable<string?[]> rows)
    {
        foreach (var row in rows)
        {
            if (row.Length < 11 || string.IsNullOrEmpty(row[0]) || !OpenCodeSqliteReader.TryParseMillis(row[2], out var time)) continue;
            var model = row[3] is { Length: > 0 } current ? current : row[4] ?? "";
            yield return new TokenEntry("opencode:" + row[0], time, model,
                OpenCodeSqliteReader.ParseCount(row[5]), OpenCodeSqliteReader.ParseCount(row[6]), OpenCodeSqliteReader.ParseCount(row[7]),
                0, OpenCodeSqliteReader.ParseCount(row[8]) + OpenCodeSqliteReader.ParseCount(row[9]), OpenCodeSqliteReader.ParseCost(row[10]));
        }
    }
}
